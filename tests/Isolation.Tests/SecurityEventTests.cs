using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;
using Synvro.Modules.Audit.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Security events (FR-AUD-005, AS-AUD-07) on real PostgreSQL: raised by the database from the audit records as they are stored, so no writer can leave one out. Records go through the
/// real unit of work and writer, as the application role.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class SecurityEventTests(PostgresFixture pg)
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "s", new Uri("https://s.auth.localhost/"));
    }

    private sealed record Allow(bool Allowed) : IPermissionAuthorizer
    {
        public List<string> Asked { get; } = [];

        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken)
        {
            Asked.Add(permission);
            return Task.FromResult(Allowed);
        }
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private async Task RecordAsync(Guid organization, string action, string targetType, string targetId, string outcome = "success", DateTimeOffset? at = null)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var payload = System.Text.Json.JsonSerializer.Serialize(new { action, actor = new { Type = "anonymous" }, target = new { Type = targetType, Id = targetId }, outcome });
        await AuditOutbox.InsertAsync(uow.Connection, uow.Transaction, AuditOutbox.Recorded, organization, payload, "corr-s", at ?? Now, default);
        await uow.CommitAsync(default);
    }

    private async Task FailSignInsAsync(Guid organization, Guid user, int count, DateTimeOffset? at = null)
    {
        for (var i = 0; i < count; i++)
        {
            await RecordAsync(organization, "user.sign_in", "user", user.ToString(), "failure", at);
        }
    }

    private async Task<SecurityEventPage> ListAsync(Guid organization, string? severity = null, int? limit = null, string? cursor = null)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        var queries = new SecurityEventQueries(new PostgresSecurityEventReader(uow), new Allow(true), uow, new Accessor(organization));
        var result = await queries.ListAsync(severity, limit, cursor, default);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        return result.Value;
    }

    [Fact]
    [Trait("FR", "FR-AUD-005")]
    [Trait("AS", "AS-AUD-07")]
    public async Task The_twentieth_failed_sign_in_of_an_account_within_five_minutes_raises_one_event()
    {
        var (organization, user) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        await FailSignInsAsync(organization, user, 19);
        Assert.Empty((await ListAsync(organization)).Items);

        await FailSignInsAsync(organization, user, 1);
        var raised = Assert.Single((await ListAsync(organization)).Items);
        Assert.Equal(("login_failure_burst", "medium", user.ToString()), (raised.Type, raised.Severity, raised.Subject));
        Assert.Equal(20, raised.Data.GetProperty("count").GetInt32());

        await FailSignInsAsync(organization, user, 25);
        Assert.Single((await ListAsync(organization)).Items);
    }

    [Fact]
    [Trait("FR", "FR-AUD-005")]
    [Trait("AS", "AS-AUD-07")]
    public async Task Failures_older_than_five_minutes_of_another_account_or_successes_do_not_count()
    {
        var (organization, user) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        await FailSignInsAsync(organization, user, 10, Now.AddMinutes(-6));
        await FailSignInsAsync(organization, user, 10);
        await FailSignInsAsync(organization, Guid.CreateVersion7(), 10);
        for (var i = 0; i < 10; i++)
        {
            await RecordAsync(organization, "user.sign_in", "user", user.ToString());
        }

        Assert.Empty((await ListAsync(organization)).Items);
    }

    [Fact]
    [Trait("FR", "FR-AUD-005")]
    [Trait("AS", "AS-AUD-07")]
    public async Task A_refresh_token_reuse_and_a_key_revocation_raise_high_events_and_a_refused_revocation_none()
    {
        var (organization, user) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        await RecordAsync(organization, "key.revoke", "key", "kid-refused", "denied");
        await RecordAsync(organization, "key.revoke", "key", "kid-1");
        await RecordAsync(organization, "token.refresh.reuse", "user", user.ToString(), "failure", Now.AddSeconds(1));
        await RecordAsync(organization, "token.refresh.reuse", "user", user.ToString(), "failure", Now.AddSeconds(2));

        var events = (await ListAsync(organization)).Items;
        Assert.Equal(
            [("refresh_reuse_detected", "high", user.ToString()), ("key_revoked", "high", "kid-1")],
            events.Select(e => (e.Type, e.Severity, e.Subject)));
    }

    [Fact]
    [Trait("FR", "FR-AUD-005")]
    public async Task An_organization_reads_its_own_events_only_newest_first_in_pages_and_by_severity()
    {
        var (organization, other, user) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        for (var i = 0; i < 3; i++)
        {
            await RecordAsync(organization, "key.revoke", "key", $"kid-{i}", at: Now.AddSeconds(i));
        }

        await FailSignInsAsync(organization, user, 20, Now.AddSeconds(10));
        await RecordAsync(other, "key.revoke", "key", "kid-other");

        var first = await ListAsync(organization, limit: 3);
        var second = await ListAsync(organization, limit: 3, cursor: first.NextCursor);

        Assert.Equal([user.ToString(), "kid-2", "kid-1"], first.Items.Select(e => e.Subject));
        Assert.Equal(["kid-0"], second.Items.Select(e => e.Subject));
        Assert.Null(second.NextCursor);
        Assert.Equal(["login_failure_burst"], (await ListAsync(organization, severity: "medium")).Items.Select(e => e.Type));
    }

    [Fact]
    [Trait("FR", "FR-AUD-005")]
    public async Task Without_audit_read_nothing_is_listed_and_a_filter_that_cannot_be_applied_is_refused()
    {
        var organization = Guid.CreateVersion7();
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        var allow = new Allow(false);

        var refused = await new SecurityEventQueries(new PostgresSecurityEventReader(uow), allow, uow, new Accessor(organization)).ListAsync(null, null, null, default);
        var queries = new SecurityEventQueries(new PostgresSecurityEventReader(uow), new Allow(true), uow, new Accessor(organization));

        Assert.Equal("authz.denied", refused.Error.Code);
        Assert.Equal(["audit.read"], allow.Asked);
        Assert.Equal("audit.filter_invalid", (await queries.ListAsync("urgent", null, null, default)).Error.Code);
        Assert.Equal("request.invalid_cursor", (await queries.ListAsync(null, null, "not-a-cursor", default)).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AUD-005")]
    [Trait("AS", "AS-AUD-07")]
    public async Task Each_raised_event_is_queued_for_the_worker_once_with_ids_only()
    {
        var (organization, user) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await FailSignInsAsync(organization, user, 25);
        var raised = Assert.Single((await ListAsync(organization)).Items);

        await using var command = pg.Migrator.CreateCommand("SELECT (payload -> 'data')::text FROM core.outbox_messages WHERE organization_id = @o AND type = 'security.event_raised'");
        command.Parameters.AddWithValue("o", organization);
        var queued = new List<string>();
        await using (var r = await command.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                queued.Add(r.GetString(0));
            }
        }

        var data = System.Text.Json.JsonSerializer.Deserialize<SecurityEventRaised>(Assert.Single(queued), System.Text.Json.JsonSerializerOptions.Web)!;
        Assert.Equal(new SecurityEventRaised(raised.Id, "login_failure_burst", "medium", user.ToString()), data);
    }

    [Fact]
    [Trait("FR", "FR-AUD-005")]
    [Trait("AS", "AS-AUD-07")]
    public async Task The_people_to_alert_are_the_security_admins_and_without_any_the_owners()
    {
        var (organization, owner, admin, member) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        async Task AssignAsync(Guid user, string role)
        {
            await using var insert = pg.Migrator.CreateCommand(
                "INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (gen_random_uuid(), @o, 'user', @u, @r, @u)");
            insert.Parameters.AddWithValue("o", organization);
            insert.Parameters.AddWithValue("u", user);
            insert.Parameters.AddWithValue("r", role);
            await insert.ExecuteNonQueryAsync();
        }

        var directory = new Synvro.Modules.Authorization.Infrastructure.PostgresSecurityAdminDirectory(pg.App);
        await AssignAsync(owner, "organization-owner");
        await AssignAsync(member, "auditor");
        Assert.Equal([owner], await directory.UsersToAlertAsync(organization, default));

        await AssignAsync(admin, "security-admin");
        Assert.Equal([admin], await directory.UsersToAlertAsync(organization, default));
    }

    [Theory]
    [Trait("FR", "FR-AUD-005")]
    [InlineData("INSERT INTO audit.security_events (id, organization_id, occurred_at, type, severity, data_jsonb) VALUES (gen_random_uuid(), gen_random_uuid(), now(), 'x', 'low', '{}')")]
    [InlineData("UPDATE audit.security_events SET severity = 'info'")]
    [InlineData("DELETE FROM audit.security_events")]
    public async Task The_application_role_cannot_write_change_or_remove_events(string sql)
    {
        await using var command = pg.App.CreateCommand(sql);

        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => command.ExecuteNonQueryAsync());

        Assert.Equal("42501", refused.SqlState);
    }
}
