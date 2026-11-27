using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Api;
using Synvro.Modules.Audit.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// <c>POST /admin/v1/audit:verify</c> and the daily anchors (FR-AUD-002, ADR-010) on the real stack. A test that damages a chain damages only the chain of its own new organization.
/// The exporter anchors every chain of the shared database once a day, so no test assumes anything about the anchors of the platform chain.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class AuditVerifyTests(PostgresFixture pg) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("synvro-anchors-").FullName;
    private readonly Time _time = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed class Time : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Caller : IPermissionAuthorizer, IStepUpVerifier, IPlatformCaller, ICurrentActor
    {
        public bool Allowed { get; set; } = true;

        public bool Platform { get; set; }

        public List<string> Asked { get; } = [];

        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());

        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken)
        {
            Asked.Add(permission);
            return Task.FromResult(Allowed);
        }

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken) => Task.FromResult(Platform);
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "t", new Uri("https://t.auth.localhost/"));
    }

    private sealed record Reply(HttpStatusCode Status, JsonElement Body)
    {
        public bool Verified => Body.GetProperty("verified").GetBoolean();

        public bool AnchorMatch => Body.GetProperty("anchorMatch").GetBoolean();

        public long Checked => Body.GetProperty("eventsChecked").GetInt64();

        public Guid? FirstBroken => Body.TryGetProperty("firstBrokenEventId", out var id) ? id.GetGuid() : null;
    }

    private async Task<Reply> VerifyAsync(Guid organization, string query = "", Caller? caller = null, string? folder = "")
    {
        var who = caller ?? new Caller();
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddLogging();
                s.AddSynvroHttp();
                s.AddSynvroCommands();
                s.AddSynvroPersistence(pg.AppConnectionString);
                s.AddSingleton<IPermissionAuthorizer>(who);
                s.AddSingleton<IStepUpVerifier>(who);
                s.AddSingleton<IPlatformCaller>(who);
                s.AddSingleton<ICurrentActor>(who);
                s.AddSingleton<IClock, UtcClock>();
                s.AddAuditModule(new AuditAnchorOptions(folder == string.Empty ? _folder : folder));
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (context, next) =>
                {
                    context.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Accessor(organization).Current!);
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapAuditApi());
            })).StartAsync();
        using var response = await host.GetTestClient().PostAsync("/admin/v1/audit:verify" + query, null);
        var text = await response.Content.ReadAsStringAsync();
        return new Reply(response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private async Task WriteAsync(Guid organization, int count, DateTimeOffset? at = null)
    {
        for (var i = 0; i < count; i++)
        {
            await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
            await uow.BeginAsync(default);
            await new OutboxAuditWriter(uow).WriteAsync(
                new AuditRecord("user.create", new OrganizationId(organization), new EventActor("user", Guid.CreateVersion7()), "corr-v", at?.AddMinutes(i) ?? DateTimeOffset.UtcNow), default);
            await uow.CommitAsync(default);
        }
    }

    private async Task ExportAsync() =>
        await new AuditAnchorExporter(pg.App, new AuditAnchorOptions(_folder), _time, NullLogger<AuditAnchorExporter>.Instance).ExportAsync(default);

    private string[] FilesOf(Guid organization) => [.. Directory.GetFiles(_folder, organization + "_*.json").Order(StringComparer.Ordinal)];

    private async Task<int> SqlAsync(string sql, Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("s", organization.ToString());
        return await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("s", organization.ToString());
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private Task<Guid> IdAsync(Guid organization, long seq) =>
        ScalarAsync<Guid>($"SELECT id FROM audit.audit_events WHERE scope_key = @s AND seq = {seq}", organization);

    /// <summary>What someone with the database owner's rights can do: change a record, then recompute every later hash and the head, so that the chain holds again.</summary>
    private async Task RewriteAsync(Guid organization, long from, long last)
    {
        await SqlAsync($"UPDATE audit.audit_events SET action = 'user.delete' WHERE scope_key = @s AND seq = {from}", organization);
        for (var seq = from; seq <= last; seq++)
        {
            if (seq > 1)
            {
                await SqlAsync($"UPDATE audit.audit_events SET prev_hash = (SELECT hash FROM audit.audit_events WHERE scope_key = @s AND seq = {seq - 1}) WHERE scope_key = @s AND seq = {seq}", organization);
            }

            await SqlAsync($"UPDATE audit.audit_events e SET hash = audit.event_hash(e.*) WHERE e.scope_key = @s AND e.seq = {seq}", organization);
        }

        await SqlAsync($"UPDATE audit.chain_heads SET last_hash = (SELECT hash FROM audit.audit_events WHERE scope_key = @s AND seq = {last}) WHERE scope_key = @s", organization);
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task An_intact_chain_with_a_matching_anchor_verifies()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 3);
        await ExportAsync();

        var reply = await VerifyAsync(organization);

        Assert.Equal((HttpStatusCode.OK, true, true, 3L, (Guid?)null), (reply.Status, reply.Verified, reply.AnchorMatch, reply.Checked, reply.FirstBroken));
        Assert.True(reply.Body.GetProperty("from").GetDateTimeOffset() <= reply.Body.GetProperty("to").GetDateTimeOffset());
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task A_modified_record_is_reported_and_the_anchor_after_it_no_longer_matches()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 4);
        await ExportAsync();
        Assert.Equal(1, await SqlAsync("UPDATE audit.audit_events SET action = 'user.delete' WHERE scope_key = @s AND seq = 2", organization));

        var reply = await VerifyAsync(organization);

        Assert.Equal((false, false, (Guid?)await IdAsync(organization, 2)), (reply.Verified, reply.AnchorMatch, reply.FirstBroken));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task A_consistently_rewritten_chain_is_caught_by_the_anchor_only()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 4);
        await ExportAsync();
        await RewriteAsync(organization, 2, 4);

        var compared = await VerifyAsync(organization);
        var without = await VerifyAsync(organization, folder: null);

        Assert.Equal((false, false, (Guid?)null), (compared.Verified, compared.AnchorMatch, compared.FirstBroken));
        // Without the anchors the same chain looks whole, and the answer must not claim that an anchor confirmed it.
        Assert.Equal((true, false), (without.Verified, without.AnchorMatch));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task Removing_the_newest_records_together_with_the_head_is_caught_by_the_anchor()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 3);
        await ExportAsync();
        await SqlAsync("DELETE FROM audit.audit_events WHERE scope_key = @s AND seq = 3", organization);
        await SqlAsync("UPDATE audit.chain_heads SET last_seq = 2, last_hash = (SELECT hash FROM audit.audit_events WHERE scope_key = @s AND seq = 2) WHERE scope_key = @s", organization);

        var reply = await VerifyAsync(organization);

        Assert.Equal((false, false), (reply.Verified, reply.AnchorMatch));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task Removing_the_head_does_not_hide_missing_records()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 3);
        await SqlAsync("DELETE FROM audit.chain_heads WHERE scope_key = @s", organization);

        var reply = await VerifyAsync(organization);

        Assert.False(reply.Verified);
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task Without_an_anchor_the_chain_is_checked_and_no_match_is_claimed()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 2);

        var empty = await VerifyAsync(organization);
        var unset = await VerifyAsync(organization, folder: null);
        var gone = await VerifyAsync(organization, folder: Path.Combine(_folder, "not-mounted"));

        foreach (var reply in new[] { empty, unset, gone })
        {
            Assert.Equal((HttpStatusCode.OK, true, false), (reply.Status, reply.Verified, reply.AnchorMatch));
        }
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task A_removed_anchor_file_is_a_mismatch_and_is_not_written_again()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 2);
        await ExportAsync();
        File.Delete(Assert.Single(FilesOf(organization)));
        await ExportAsync(); // the same day: writing it again would replace the evidence with whatever the database holds now

        var reply = await VerifyAsync(organization);

        Assert.Empty(FilesOf(organization));
        Assert.Equal((false, false), (reply.Verified, reply.AnchorMatch));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"version\":1,\"scope\":\"platform\",\"day\":\"2026-01-01\",\"lastSeq\":1,\"hash\":\"00\"}")] // another chain's content under this chain's name
    [Trait("FR", "FR-AUD-002")]
    public async Task An_unreadable_anchor_file_is_a_mismatch(string content)
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 2);
        await ExportAsync();
        await File.WriteAllTextAsync(Assert.Single(FilesOf(organization)), content);

        var reply = await VerifyAsync(organization);

        Assert.Equal((false, false), (reply.Verified, reply.AnchorMatch));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task One_anchor_per_chain_and_day_is_written_and_never_replaced()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 1);
        await ExportAsync();
        var first = Assert.Single(FilesOf(organization));
        var content = await File.ReadAllTextAsync(first);

        await WriteAsync(organization, 1);
        await ExportAsync();

        Assert.Equal(content, await File.ReadAllTextAsync(Assert.Single(FilesOf(organization))));

        _time.Now = _time.Now.AddDays(1);
        await ExportAsync();

        Assert.Equal(2, FilesOf(organization).Length);
        Assert.Equal(2L, await ScalarAsync<long>("SELECT count(*) FROM audit.anchors WHERE scope_key = @s AND exported_at IS NOT NULL", organization));
        var anchor = JsonDocument.Parse(await File.ReadAllTextAsync(FilesOf(organization)[1])).RootElement;
        Assert.Equal(2, anchor.GetProperty("lastSeq").GetInt64());
        Assert.Equal(await ScalarAsync<string>("SELECT encode(last_hash, 'hex') FROM audit.chain_heads WHERE scope_key = @s", organization), anchor.GetProperty("hash").GetString());
        var reply = await VerifyAsync(organization); // last: the check records itself, which moves the head
        Assert.Equal((true, true), (reply.Verified, reply.AnchorMatch));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task A_missing_folder_is_not_created_and_no_anchor_counts_as_exported()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 1);
        var missing = Path.Combine(_folder, "not-mounted");

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            new AuditAnchorExporter(pg.App, new AuditAnchorOptions(missing), _time, NullLogger<AuditAnchorExporter>.Instance).ExportAsync(default));

        Assert.False(Directory.Exists(missing)); // a folder made in the container would keep the "off-host" copies on the host
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM audit.anchors WHERE scope_key = @s", organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public void A_relative_anchor_folder_is_refused() => Assert.Throws<InvalidOperationException>(() => new AuditAnchorOptions("anchors"));

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task A_range_is_checked_with_its_neighbours_so_records_removed_from_it_are_found()
    {
        var organization = Guid.CreateVersion7();
        var day = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        await WriteAsync(organization, 1, day);
        await WriteAsync(organization, 2, day.AddDays(1));
        await WriteAsync(organization, 1, day.AddDays(2));
        var range = "?from=2026-03-02T00:00:00Z&to=2026-03-02T23:59:59Z";

        var intact = await VerifyAsync(organization, range, folder: null);
        await SqlAsync("DELETE FROM audit.audit_events WHERE scope_key = @s AND seq IN (2, 3)", organization);
        var emptied = await VerifyAsync(organization, range, folder: null);

        Assert.Equal((true, 4L), (intact.Verified, intact.Checked));
        Assert.Equal(DateTimeOffset.Parse("2026-03-02T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture), intact.Body.GetProperty("from").GetDateTimeOffset());
        Assert.False(emptied.Verified);
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task A_range_is_followed_to_the_next_anchor_so_a_rewrite_inside_it_is_found()
    {
        var organization = Guid.CreateVersion7();
        var day = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            await WriteAsync(organization, 1, day.AddDays(i));
        }

        await ExportAsync(); // covers record 5, far after the range below
        await RewriteAsync(organization, 2, 5);

        var reply = await VerifyAsync(organization, "?from=2026-03-02T00:00:00Z&to=2026-03-02T23:59:59Z");

        Assert.Equal((false, false), (reply.Verified, reply.AnchorMatch));
    }

    [Theory]
    [InlineData("?from=yesterday")]
    [InlineData("?to=2026-13-01T00:00:00Z")]
    [InlineData("?from=2026-03-02T00:00:00Z&to=2026-03-01T00:00:00Z")]
    [InlineData("?chain=all")]
    [Trait("FR", "FR-AUD-002")]
    public async Task A_bad_range_or_chain_is_refused(string query)
    {
        var reply = await VerifyAsync(Guid.CreateVersion7(), query);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task Verifying_needs_the_permission_and_is_itself_audited()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, 1);

        var refused = await VerifyAsync(organization, caller: new Caller { Allowed = false });
        var caller = new Caller();
        var allowed = await VerifyAsync(organization, caller: caller);

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.OK), (refused.Status, allowed.Status));
        Assert.Equal(["audit.verify"], caller.Asked);
        Assert.Equal(
            $"audit.verify organization {organization} {caller.Actor.Id}",
            await ScalarAsync<string>("SELECT string_agg(action || ' ' || target_type || ' ' || target_id || ' ' || actor_id, ',') FROM audit.audit_events WHERE scope_key = @s AND seq > 1", organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-09")]
    public async Task An_organization_checks_only_its_own_chain()
    {
        var mine = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await WriteAsync(mine, 2);
        await WriteAsync(other, 3);
        await ExportAsync();
        await SqlAsync("UPDATE audit.audit_events SET action = 'user.delete' WHERE scope_key = @s AND seq = 1", other);

        var reply = await VerifyAsync(mine);

        Assert.Equal((true, true, 2L), (reply.Verified, reply.AnchorMatch, reply.Checked));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-09")]
    public async Task The_platform_chain_is_for_platform_callers_only()
    {
        var organization = Guid.CreateVersion7();

        var tenant = await VerifyAsync(organization, "?chain=platform");
        var platform = await VerifyAsync(organization, "?chain=platform", new Caller { Platform = true }, folder: null);
        var again = await VerifyAsync(organization, "?chain=platform", new Caller { Platform = true }, folder: null);

        Assert.Equal(HttpStatusCode.Forbidden, tenant.Status);
        Assert.Equal((HttpStatusCode.OK, true), (platform.Status, platform.Verified));
        Assert.True(again.Checked > platform.Checked); // it grew by what the first check recorded: entering the platform scope
        Assert.Equal(2L, await ScalarAsync<long>("SELECT count(*) FROM audit.audit_events WHERE scope_key = @s AND action = 'audit.verify_platform' AND target_type IS NULL", organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-04")]
    public async Task The_application_role_cannot_change_or_remove_anchor_rows_and_sees_only_its_own()
    {
        var mine = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await WriteAsync(mine, 1);
        await WriteAsync(other, 1);
        await ExportAsync();

        foreach (var sql in new[] { "UPDATE audit.anchors SET last_seq = 9", "DELETE FROM audit.anchors", "INSERT INTO audit.anchors VALUES (current_date, 'x', 1, decode(repeat('00', 32), 'hex'), now())" })
        {
            await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(mine));
            await uow.BeginAsync(default);
            await using var command = new NpgsqlCommand(sql, uow.Connection, uow.Transaction);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }

        await using var read = new NpgsqlUnitOfWork(pg.App, new Accessor(mine));
        await read.BeginAsync(default);
        await using var query = new NpgsqlCommand("SELECT string_agg(DISTINCT scope_key, ',') FROM audit.anchors", read.Connection, read.Transaction);
        Assert.Equal(mine.ToString(), await query.ExecuteScalarAsync());
    }
}
