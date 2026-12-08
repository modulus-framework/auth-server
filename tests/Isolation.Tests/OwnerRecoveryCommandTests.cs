using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Web.RateLimiting;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>
/// FR-RLM-009: request, approval and cancellation through the real command pipeline on a real database, with the records read from the audit store itself. Faked: who the caller is, what
/// module 013 and module 002 answer about owners and platform roles, and which organization is the Platform Organization (the shared test database may have its own).
/// </summary>
[Collection("postgres")]
[Trait("FR", "FR-RLM-009")]
public partial class OwnerRecoveryCommandTests(PostgresFixture pg)
{
    private const string Address = "recovery-canary@claimant.example";

    private sealed record Context(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    /// <summary>Who calls, what they may do and what the other modules answer.</summary>
    private sealed class World : ICurrentActor, IPermissionAuthorizer, IStepUpVerifier, IPlatformCaller, IOrganizationOwnerDirectory, IPlatformAdminRoleSource, ICorrelationContext, IClock
    {
        public Guid PlatformId { get; } = Guid.CreateVersion7();

        public EventActor Actor { get; set; } = new("anonymous", null);

        public bool Permitted { get; set; } = true;

        public bool SteppedUp { get; set; } = true;

        public HashSet<Guid> PlatformOwners { get; } = [];

        public Dictionary<Guid, List<Guid>> Owners { get; } = [];

        public bool FailAudit { get; set; }

        public string Id => "it-recovery-cmd";

        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(Permitted);

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(SteppedUp);

        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(Actor.Type == "platform_admin");

        public Task<IReadOnlyList<Guid>> UserOwnersAsync(Guid organizationId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>(Owners.GetValueOrDefault(organizationId) ?? []);

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken ct) =>
            Task.FromResult<string?>(organizationId != PlatformId ? null : PlatformOwners.Contains(userRef) ? "platform-owner" : "platform-admin");
    }

    private sealed class Parties(World world, IOwnerRecoveryParties real) : IOwnerRecoveryParties
    {
        public Task<Guid?> PlatformOrganizationIdAsync(CancellationToken ct) => Task.FromResult<Guid?>(world.PlatformId);

        public Task<bool> OrganizationExistsAsync(Guid organizationId, CancellationToken ct) => real.OrganizationExistsAsync(organizationId, ct);
    }

    /// <summary>The real audit writer, which can be made to fail on the second record of a step.</summary>
    private sealed class FailingSecondWrite(World world, OutboxAuditWriter real) : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct) =>
            world.FailAudit && record.SecondTrail ? throw new InvalidOperationException("audit store down") : real.WriteAsync(record, ct);
    }

    private ServiceProvider Services(World world)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddTenantSignOutForTests();
        s.AddRefusalAudit();
        s.AddSingleton(TimeProvider.System);
        s.Replace(ServiceDescriptor.Singleton<IRateCounterStore>(new InMemoryRateCounterStore(TimeProvider.System)));
        s.AddScoped<OutboxAuditWriter>();
        s.Replace(ServiceDescriptor.Scoped<IAuditWriter>(sp => new FailingSecondWrite(world, sp.GetRequiredService<OutboxAuditWriter>())));
        s.Replace(ServiceDescriptor.Singleton<IOwnerRecoveryParties>(sp => new Parties(world, new PostgresOwnerRecoveryParties(sp.GetRequiredService<NpgsqlDataSource>()))));
        s.AddSingleton<ICurrentActor>(world);
        s.AddSingleton<IPermissionAuthorizer>(world);
        s.AddSingleton<IStepUpVerifier>(world);
        s.AddSingleton<IPlatformCaller>(world);
        s.AddSingleton<IOrganizationOwnerDirectory>(world);
        s.AddSingleton<IPlatformAdminRoleSource>(world);
        s.AddSingleton<ICorrelationContext>(world);
        s.AddSingleton<IClock>(world);
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        s.AddOwnerRecoveryExpiryJob();
        return s.BuildServiceProvider();
    }

    private sealed class Case(ServiceProvider services, World world, Guid organization, Guid owner) : IAsyncDisposable
    {
        public World World => world;

        public Guid Organization => organization;

        public AsyncServiceScope NewScope() => services.CreateAsyncScope();

        public Guid Owner => owner;

        public Guid Requester { get; } = Guid.CreateVersion7();

        public Guid Admin { get; } = Guid.CreateVersion7();

        public Guid PlatformOwner { get; } = Guid.CreateVersion7();

        public async Task<Result<T>> SendAsync<T>(ICommand<T> command, Guid context, string actorType, Guid actor)
        {
            world.Actor = new EventActor(actorType, actor);
            await using var scope = services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Context(new OrganizationId(context), "x", new Uri("https://x.auth.localhost/")));
            return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
        }

        public Task<Result<OwnerRecoveryRef>> RequestAsync(Guid? by = null, string actorType = "platform_admin") =>
            SendAsync(new RequestOwnerRecoveryCommand(organization, Address, "owner left", "T-1"), world.PlatformId, actorType, by ?? Requester);

        public Task<Result<OwnerRecoveryRef>> ApproveAsync(Guid recovery, Guid by, string actorType = "platform_admin") =>
            SendAsync(new ApproveOwnerRecoveryCommand(organization, recovery), world.PlatformId, actorType, by);

        public Task<Result<OwnerRecoveryNoticeDto>> CancelAsync(Guid recovery, Guid by, string actorType = "user") =>
            SendAsync(new CancelOwnerRecoveryCommand(recovery), organization, actorType, by);

        /// <summary>One run of the Worker's job, as the system. The job looks at every organization, those of other tests too.</summary>
        public Task<int> RunExpiryAsync()
        {
            world.Actor = new EventActor("system", null);
            return services.GetRequiredService<OwnerRecoveryExpiryJob>().RunAsync(default);
        }

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    private async Task<Case> NewCaseAsync()
    {
        var world = new World();
        var services = Services(world);
        var slug = "rec-" + Guid.NewGuid().ToString("N")[..8];
        world.Actor = new EventActor("platform_admin", Guid.CreateVersion7());
        Guid organization;
        await using (var scope = services.CreateAsyncScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Recovery", slug, $"{slug}.auth.localhost", null, "first@example.test"));
            organization = created.Value.Id;
        }

        await ExecuteAsync("UPDATE organizations.organizations SET status = 'Active' WHERE id = @o", organization);
        var owner = Guid.CreateVersion7();
        world.Owners[organization] = [owner];
        var test = new Case(services, world, organization, owner);
        world.PlatformOwners.Add(test.PlatformOwner);
        return test;
    }

    private async Task ExecuteAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>The owner recovery records of one chain of the audit store, as "action outcome".</summary>
    private async Task<List<string>> TrailAsync(Guid chain)
    {
        await using var command = pg.Migrator.CreateCommand("SELECT action || ' ' || outcome FROM audit.audit_events WHERE scope_key = @s AND action LIKE 'organization.owner_recovery.%' ORDER BY seq");
        command.Parameters.AddWithValue("s", chain.ToString());
        var rows = new List<string>();
        await using var r = await command.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add(r.GetString(0));
        }

        return rows;
    }

    private Task<string> StatusAsync(Guid organization) =>
        ScalarAsync("SELECT coalesce(string_agg(status, ','), '') FROM organizations.owner_recoveries WHERE organization_id = @o", organization);

    [Fact]
    [Trait("AS", "AS-RLM-19")]
    [Trait("AS", "AS-RLM-27")]
    public async Task Request_two_approvals_and_an_owner_cancel_are_each_recorded_once_in_both_trails_without_the_address()
    {
        await using var t = await NewCaseAsync();

        var requested = await t.RequestAsync();
        Assert.True(requested.IsSuccess, requested.IsFailure ? requested.Error.Code : null);
        var id = requested.Value.Id;
        Assert.True((await t.ApproveAsync(id, t.Admin)).IsSuccess);
        Assert.Equal("AwaitingApproval", await StatusAsync(t.Organization));
        Assert.True((await t.ApproveAsync(id, t.PlatformOwner)).IsSuccess);
        Assert.Equal("Waiting", await StatusAsync(t.Organization));
        var cancelled = await t.CancelAsync(id, t.Owner);
        Assert.True(cancelled.IsSuccess, cancelled.IsFailure ? cancelled.Error.Code : null);
        Assert.Equal(("Cancelled", (string?)null), (cancelled.Value.Status, cancelled.Value.OwnerEmail));
        Assert.Equal("Cancelled", await StatusAsync(t.Organization));

        string[] expected = ["organization.owner_recovery.request success", "organization.owner_recovery.approve success", "organization.owner_recovery.approve success", "organization.owner_recovery.cancel success"];
        Assert.Equal(expected, await TrailAsync(t.World.PlatformId));
        Assert.Equal(expected, await TrailAsync(t.Organization));
        Assert.Equal("8", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE action LIKE 'organization.owner_recovery.%' AND target_type = 'organization' AND target_id = @o::text", t.Organization));
        // AS-RLM-27: nothing that leaves the store holds the address.
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE payload::text ILIKE '%recovery-canary%' AND @o IS NOT NULL", t.Organization));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE data_jsonb::text ILIKE '%recovery-canary%' AND @o IS NOT NULL", t.Organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-19")]
    public async Task A_refused_approval_changes_nothing_and_is_recorded_in_both_trails()
    {
        await using var t = await NewCaseAsync();
        var id = (await t.RequestAsync()).Value.Id;

        var own = await t.ApproveAsync(id, t.Requester);

        Assert.Equal("organization.owner_recovery_self_approval", own.Error.Code);
        string[] expected = ["organization.owner_recovery.request success", "organization.owner_recovery.approve denied"];
        Assert.Equal(expected, await TrailAsync(t.World.PlatformId));
        Assert.Equal(expected, await TrailAsync(t.Organization));
        Assert.Equal("AwaitingApproval", await StatusAsync(t.Organization));
    }

    [Theory]
    [Trait("AS", "AS-RLM-20")]
    [InlineData("platform_admin", false, true, "auth.step_up_required")]
    [InlineData("platform_admin", true, false, "authz.denied")]
    [InlineData("client", true, true, "authz.denied")]
    [InlineData("user", true, true, "authz.denied")]
    public async Task Without_step_up_permission_or_a_platform_person_nothing_can_be_requested_or_approved(string actorType, bool stepUp, bool permitted, string code)
    {
        await using var t = await NewCaseAsync();
        var id = (await t.RequestAsync()).Value.Id;
        (t.World.SteppedUp, t.World.Permitted) = (stepUp, permitted);

        Assert.Equal(code, (await t.ApproveAsync(id, t.PlatformOwner, actorType)).Error.Code);
        Assert.Equal(code, (await t.RequestAsync(t.Admin, actorType)).Error.Code);

        Assert.Equal("AwaitingApproval", await StatusAsync(t.Organization));
        Assert.Equal("0", await ScalarAsync("SELECT count(first_approver) FROM organizations.owner_recoveries WHERE organization_id = @o", t.Organization));
        // Only a platform administrator's refusal reaches the organization's trail: nobody else may write into another organization's.
        var inOrganization = await TrailAsync(t.Organization);
        Assert.Equal(actorType == "platform_admin" ? 3 : 1, inOrganization.Count);
    }

    [Fact]
    [Trait("AS", "AS-RLM-21")]
    public async Task An_organization_without_an_accepted_owner_or_not_active_or_unknown_is_refused()
    {
        await using var t = await NewCaseAsync();

        t.World.Owners.Clear();
        Assert.Equal("organization.owner_recovery_no_accepted_owner", (await t.RequestAsync()).Error.Code);

        t.World.Owners[t.Organization] = [t.Owner];
        await ExecuteAsync("UPDATE organizations.organizations SET status = 'Suspended' WHERE id = @o", t.Organization);
        Assert.Equal("organization.invalid_state", (await t.RequestAsync()).Error.Code);

        var unknown = await t.SendAsync(new RequestOwnerRecoveryCommand(Guid.CreateVersion7(), Address, "r", "t"), t.World.PlatformId, "platform_admin", t.Requester);
        Assert.Equal("organization.not_found", unknown.Error.Code);
        Assert.Equal(string.Empty, await StatusAsync(t.Organization));
        Assert.Empty(await TrailAsync(t.Organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-21")]
    public async Task An_accepted_owner_invitation_counts_even_when_nobody_holds_the_role_now()
    {
        await using var t = await NewCaseAsync();
        t.World.Owners.Clear();
        await ExecuteAsync("UPDATE organizations.owner_invitations SET email = NULL, accepted_user_id = gen_random_uuid(), accepted_at = now() WHERE organization_id = @o", t.Organization);

        Assert.True((await t.RequestAsync()).IsSuccess);
    }

    [Fact]
    [Trait("AS", "AS-RLM-22")]
    public async Task A_second_request_is_refused_while_one_is_open()
    {
        await using var t = await NewCaseAsync();
        Assert.True((await t.RequestAsync()).IsSuccess);

        var second = await t.RequestAsync(t.Admin);

        Assert.Equal(("organization.owner_recovery_open", ErrorKind.Conflict), (second.Error.Code, second.Error.Kind));
        Assert.Equal("AwaitingApproval", await StatusAsync(t.Organization));
        Assert.Single(await TrailAsync(t.Organization));
    }

    [Fact]
    public async Task Nothing_can_be_approved_once_the_organization_has_left_Active_or_through_another_organization()
    {
        await using var t = await NewCaseAsync();
        await using var other = await NewCaseAsync();
        var id = (await t.RequestAsync()).Value.Id;

        var crossed = await t.SendAsync(new ApproveOwnerRecoveryCommand(other.Organization, id), t.World.PlatformId, "platform_admin", t.Admin);
        Assert.Equal("organization.owner_recovery_not_found", crossed.Error.Code);

        await ExecuteAsync("UPDATE organizations.organizations SET status = 'Suspended' WHERE id = @o", t.Organization);
        Assert.Equal("organization.invalid_state", (await t.ApproveAsync(id, t.Admin)).Error.Code);
        Assert.Equal("0", await ScalarAsync("SELECT count(first_approver) FROM organizations.owner_recoveries WHERE organization_id = @o", t.Organization));
    }

    // The permission can be put in a custom role of a tenant, so it is not enough.
    [Theory]
    [Trait("AS", "AS-RLM-24")]
    [InlineData("user")]
    [InlineData("client")]
    public async Task Only_a_person_who_holds_the_owner_role_can_cancel(string actorType)
    {
        await using var t = await NewCaseAsync();
        var id = (await t.RequestAsync()).Value.Id;
        var caller = actorType == "client" ? t.Owner : Guid.CreateVersion7();

        var refused = await t.CancelAsync(id, caller, actorType);

        Assert.Equal(("organization.owner_recovery_not_owner", ErrorKind.Forbidden), (refused.Error.Code, refused.Error.Kind));
        Assert.Equal("AwaitingApproval", await StatusAsync(t.Organization));
        // Someone who is no owner cannot write into the platform's trail.
        Assert.Single(await TrailAsync(t.World.PlatformId));
    }

    [Fact]
    [Trait("AS", "AS-RLM-24")]
    public async Task An_owner_without_step_up_cannot_cancel_and_the_refusal_is_in_both_trails()
    {
        await using var t = await NewCaseAsync();
        var id = (await t.RequestAsync()).Value.Id;
        t.World.SteppedUp = false;

        Assert.Equal("auth.step_up_required", (await t.CancelAsync(id, t.Owner)).Error.Code);

        Assert.Equal("organization.owner_recovery.cancel denied", (await TrailAsync(t.Organization))[^1]);
        Assert.Equal("organization.owner_recovery.cancel denied", (await TrailAsync(t.World.PlatformId))[^1]);
        Assert.Equal("AwaitingApproval", await StatusAsync(t.Organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-24")]
    public async Task An_owner_cannot_cancel_another_organizations_recovery()
    {
        await using var t = await NewCaseAsync();
        await using var other = await NewCaseAsync();
        var id = (await other.RequestAsync()).Value.Id;

        var crossed = await t.CancelAsync(id, t.Owner);

        Assert.Equal("organization.owner_recovery_not_found", crossed.Error.Code);
        Assert.Equal("AwaitingApproval", await StatusAsync(other.Organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-27")]
    public async Task When_the_second_record_cannot_be_written_nothing_changes()
    {
        await using var t = await NewCaseAsync();
        t.World.FailAudit = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => t.RequestAsync());

        Assert.Equal(string.Empty, await StatusAsync(t.Organization));
        Assert.Empty(await TrailAsync(t.World.PlatformId));
        Assert.Empty(await TrailAsync(t.Organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-28")]
    public async Task The_command_returns_only_the_id_so_nothing_that_is_kept_for_replay_holds_the_address()
    {
        await using var t = await NewCaseAsync();

        var result = await t.RequestAsync();

        Assert.DoesNotContain("canary", JsonSerializer.Serialize(result.Value), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_real_parties_lookup_knows_which_organizations_exist()
    {
        await using var t = await NewCaseAsync();
        var real = new PostgresOwnerRecoveryParties(pg.App);

        Assert.True(await real.OrganizationExistsAsync(t.Organization, default));
        Assert.False(await real.OrganizationExistsAsync(Guid.CreateVersion7(), default));
    }
}
