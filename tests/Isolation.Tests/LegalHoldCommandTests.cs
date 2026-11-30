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
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>
/// FR-RLM-011 through the real command pipeline on a real database, with the records read from the audit store itself. Faked: who the caller is, what module 013 and module 002 answer
/// about permissions and platform roles, and which organization is the Platform Organization (the shared test database may have its own).
/// </summary>
[Collection("postgres")]
[Trait("FR", "FR-RLM-011")]
public class LegalHoldCommandTests(PostgresFixture pg)
{
    private const string Reason = "hold-canary litigation of J. Doe";

    private sealed record Context(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class World : ICurrentActor, IPermissionAuthorizer, IStepUpVerifier, IPlatformCaller, IOrganizationOwnerDirectory, IPlatformAdminRoleSource, ICorrelationContext, IClock
    {
        public Guid PlatformId { get; } = Guid.CreateVersion7();

        public Guid PlatformOwner { get; } = Guid.CreateVersion7();

        public Guid PlatformAdmin { get; } = Guid.CreateVersion7();

        public EventActor Actor { get; set; } = new("anonymous", null);

        public bool Permitted { get; set; } = true;

        public bool SteppedUp { get; set; } = true;

        public bool FailSecondAudit { get; set; }

        public string Id => "it-legal-hold";

        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(Permitted);

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(SteppedUp);

        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(Actor.Type == "platform_admin");

        public Task<IReadOnlyList<Guid>> UserOwnersAsync(Guid organizationId, CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken ct) =>
            Task.FromResult<string?>(organizationId != PlatformId ? null : userRef == PlatformOwner ? "platform-owner" : "platform-admin");
    }

    private sealed class Parties(World world, IOwnerRecoveryParties real) : IOwnerRecoveryParties
    {
        public Task<Guid?> PlatformOrganizationIdAsync(CancellationToken ct) => Task.FromResult<Guid?>(world.PlatformId);

        public Task<bool> OrganizationExistsAsync(Guid organizationId, CancellationToken ct) => real.OrganizationExistsAsync(organizationId, ct);
    }

    private sealed class FailingSecondWrite(World world, OutboxAuditWriter real) : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct) =>
            world.FailSecondAudit && record.SecondTrail ? throw new InvalidOperationException("audit store down") : real.WriteAsync(record, ct);
    }

    private ServiceProvider Services(World world)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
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
        return s.BuildServiceProvider();
    }

    private async Task<(ServiceProvider Services, World World, Guid Organization)> NewCaseAsync()
    {
        var world = new World { Actor = new EventActor("platform_admin", Guid.CreateVersion7()) };
        var services = Services(world);
        var slug = "hold-" + Guid.NewGuid().ToString("N")[..8];
        await using var scope = services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Held", slug, $"{slug}.auth.localhost", null, "first@example.test"));
        return (services, world, created.Value.Id);
    }

    private static async Task<T> AsAsync<T>(ServiceProvider services, World world, Guid? by, string actorType, Func<IServiceProvider, Task<T>> work)
    {
        world.Actor = new EventActor(actorType, by ?? world.PlatformOwner);
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Context(new OrganizationId(world.PlatformId), "x", new Uri("https://x.auth.localhost/")));
        return await work(scope.ServiceProvider);
    }

    private static Task<Result<LegalHoldDto>> SendAsync(ServiceProvider services, World world, ICommand<LegalHoldDto> command, Guid? by = null, string actorType = "platform_admin") =>
        AsAsync(services, world, by, actorType, p => p.GetRequiredService<ICommandBus>().SendAsync(command));

    private static Task<Result<LegalHoldDto>> ReadAsync(ServiceProvider services, World world, Guid organization, string actorType = "platform_admin", Guid? by = null) =>
        AsAsync(services, world, by, actorType, p => p.GetRequiredService<LegalHoldQueries>().GetAsync(organization, default));

    private async Task<string> ScalarAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private Task<string> HoldAsync(Guid organization) => ScalarAsync("SELECT coalesce(legal_hold_reason, '') FROM organizations.organizations WHERE id = @o", organization);

    /// <summary>The legal hold records of one chain of the audit store for one target, as "action outcome".</summary>
    private async Task<List<string>> TrailAsync(Guid chain, Guid target)
    {
        await using var command = pg.Migrator.CreateCommand("SELECT action || ' ' || outcome FROM audit.audit_events WHERE scope_key = @s AND target_id = @t AND action LIKE 'organization.legal_hold.%' ORDER BY seq");
        command.Parameters.AddWithValue("s", chain.ToString());
        command.Parameters.AddWithValue("t", target.ToString());
        var rows = new List<string>();
        await using var r = await command.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add(r.GetString(0));
        }

        return rows;
    }

    [Fact]
    [Trait("AS", "AS-RLM-41")]
    public async Task A_platform_owner_sets_and_releases_a_hold_with_one_record_per_trail_and_the_reason_in_neither()
    {
        var (services, world, organization) = await NewCaseAsync();
        await using var _ = services;

        var set = await SendAsync(services, world, new SetLegalHoldCommand(organization, Reason));

        Assert.True(set.IsSuccess, set.IsFailure ? set.Error.Code : null);
        Assert.Equal(new LegalHoldDto(true, Reason), set.Value);
        Assert.Equal(Reason, await HoldAsync(organization));
        Assert.Equal(new LegalHoldDto(true, Reason), (await ReadAsync(services, world, organization, by: world.PlatformAdmin)).Value);

        var released = await SendAsync(services, world, new ReleaseLegalHoldCommand(organization, Reason));

        Assert.Equal(new LegalHoldDto(false, null), released.Value);
        Assert.Equal(string.Empty, await HoldAsync(organization));
        string[] expected = ["organization.legal_hold.set success", "organization.legal_hold.release success"];
        Assert.Equal(expected, await TrailAsync(world.PlatformId, organization));
        Assert.Equal(expected, await TrailAsync(organization, organization));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE payload::text ILIKE '%hold-canary%' AND @o IS NOT NULL", organization));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE data_jsonb::text ILIKE '%hold-canary%' AND @o IS NOT NULL", organization));
    }

    [Theory]
    [Trait("AS", "AS-RLM-41")]
    [InlineData("platform_admin", "admin", true, true, "authz.denied")] // a platform administrator who is not an owner, even with the permission
    [InlineData("platform_admin", "owner", false, true, "auth.step_up_required")]
    [InlineData("platform_admin", "owner", true, false, "authz.denied")]
    [InlineData("user", "owner", true, true, "authz.denied")] // a tenant user whose role carries the permission
    [InlineData("client", "owner", true, true, "authz.denied")]
    public async Task Anyone_else_and_a_platform_owner_without_step_up_or_permission_can_neither_set_nor_release(string actorType, string who, bool stepUp, bool permitted, string code)
    {
        var (services, world, organization) = await NewCaseAsync();
        await using var _ = services;
        var by = who == "owner" ? world.PlatformOwner : world.PlatformAdmin;
        (world.SteppedUp, world.Permitted) = (stepUp, permitted);

        Assert.Equal(code, (await SendAsync(services, world, new SetLegalHoldCommand(organization, "r"), by, actorType)).Error.Code);
        Assert.Equal(string.Empty, await HoldAsync(organization));

        (world.SteppedUp, world.Permitted) = (true, true);
        Assert.True((await SendAsync(services, world, new SetLegalHoldCommand(organization, "kept"))).IsSuccess);
        (world.SteppedUp, world.Permitted) = (stepUp, permitted);
        Assert.Equal(code, (await SendAsync(services, world, new ReleaseLegalHoldCommand(organization, "r"), by, actorType)).Error.Code);
        Assert.Equal("kept", await HoldAsync(organization));
    }

    [Theory]
    [Trait("AS", "AS-RLM-41")]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Without_a_reason_nothing_changes(string? reason)
    {
        var (services, world, organization) = await NewCaseAsync();
        await using var _ = services;

        Assert.Equal("organization.reason_required", (await SendAsync(services, world, new SetLegalHoldCommand(organization, reason))).Error.Code);

        Assert.Equal(string.Empty, await HoldAsync(organization));
        Assert.Empty(await TrailAsync(organization, organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-42")]
    public async Task A_started_erasure_a_set_hold_no_hold_and_an_unknown_organization_are_refused()
    {
        var (services, world, organization) = await NewCaseAsync();
        await using var _ = services;

        Assert.Equal("organization.legal_hold_not_set", (await SendAsync(services, world, new ReleaseLegalHoldCommand(organization, "r"))).Error.Code);
        Assert.True((await SendAsync(services, world, new SetLegalHoldCommand(organization, "first"))).IsSuccess);
        Assert.Equal("organization.legal_hold_set", (await SendAsync(services, world, new SetLegalHoldCommand(organization, "second"))).Error.Code);
        Assert.Equal("organization.not_found", (await SendAsync(services, world, new SetLegalHoldCommand(Guid.CreateVersion7(), "r"))).Error.Code);
        Assert.True((await SendAsync(services, world, new ReleaseLegalHoldCommand(organization, "r"))).IsSuccess);

        await ScalarAsync("UPDATE organizations.organizations SET status = 'PendingDeletion', delete_after = now() - interval '1 minute' WHERE id = @o", organization);
        // The release above holds a start back for 7 days (FR-RLM-013): the owner of the database moves it into the past.
        await ScalarAsync("UPDATE organizations.organizations SET legal_hold_released_at = now() - interval '8 days' WHERE id = @o", organization);
        await ScalarAsync("UPDATE organizations.organizations SET erasure_started_at = now() WHERE id = @o", organization);

        Assert.Equal("organization.erasure_started", (await SendAsync(services, world, new SetLegalHoldCommand(organization, "late"))).Error.Code);
        Assert.Equal(string.Empty, await HoldAsync(organization));
    }

    [Fact]
    [Trait("AS", "AS-RLM-41")]
    public async Task A_hold_whose_second_audit_record_cannot_be_written_is_not_set()
    {
        var (services, world, organization) = await NewCaseAsync();
        await using var _ = services;
        world.FailSecondAudit = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(services, world, new SetLegalHoldCommand(organization, "r")));

        Assert.Equal(string.Empty, await HoldAsync(organization));
        Assert.Empty(await TrailAsync(world.PlatformId, organization));
    }

    // organization.read is also held by tenant roles, so the permission alone must not show a hold (the rule for every platform-wide read).
    [Theory]
    [Trait("AS", "AS-RLM-41")]
    [InlineData("user", true)]
    [InlineData("client", true)]
    [InlineData("platform_admin", false)]
    public async Task Only_a_platform_caller_with_the_permission_reads_a_hold(string actorType, bool permitted)
    {
        var (services, world, organization) = await NewCaseAsync();
        await using var _ = services;
        Assert.True((await SendAsync(services, world, new SetLegalHoldCommand(organization, Reason))).IsSuccess);
        world.Permitted = permitted;

        var read = await ReadAsync(services, world, organization, actorType);

        Assert.Equal("authz.denied", read.Error.Code);
    }
}
