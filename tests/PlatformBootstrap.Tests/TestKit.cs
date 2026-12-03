using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Domain;

namespace Synvro.Modules.PlatformBootstrap.Tests;

internal sealed class InMemoryPlatformRepository : IPlatformRepository
{
    public SetupState State { get; set; } = SetupState.Fresh();

    public Guid? PlatformOrganization { get; private set; }

    public Dictionary<Guid, PlatformAdmin> Admins { get; } = [];

    public Task<SetupState> LockSetupStateAsync(CancellationToken ct) => Task.FromResult(State);

    public Task SaveSetupStateAsync(SetupState state, Guid? platformOrganizationId, CancellationToken ct)
    {
        State = state;
        PlatformOrganization = platformOrganizationId ?? PlatformOrganization;
        return Task.CompletedTask;
    }

    public Task<Guid?> PlatformOrganizationIdAsync(CancellationToken ct) => Task.FromResult(PlatformOrganization);

    public Task AddAdminAsync(PlatformAdmin admin, CancellationToken ct)
    {
        Admins[admin.Id] = admin;
        return Task.CompletedTask;
    }

    public Task<PlatformAdmin?> FindAdminAsync(Guid id, CancellationToken ct) => Task.FromResult(Admins.GetValueOrDefault(id));

    public Dictionary<Guid, (string Email, Guid RequestId)> Invitations { get; } = [];

    public Task<bool> SetInvitationAsync(Guid adminId, string? email, Guid requestId, CancellationToken ct)
    {
        var address = email ?? (Invitations.TryGetValue(adminId, out var earlier) ? earlier.Email : null);
        if (Admins.GetValueOrDefault(adminId)?.Status != PlatformAdminStatus.Invited || address is null)
        {
            return Task.FromResult(false);
        }

        Invitations[adminId] = (address, requestId);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<PlatformAdmin>> ListAdminsAsync(int limit, Guid? afterId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PlatformAdmin>>(Admins.Values.Take(limit).ToList());

    public Task<IReadOnlyList<Guid>> ActiveOwnerUserRefsLockedAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([.. Admins.Values.Where(a => a.IsActiveOwner).Select(a => a.UserRef)]);

    public Task<bool> UpdateAdminAsync(PlatformAdmin admin, int expectedRowVersion, CancellationToken ct) => Task.FromResult(admin.RowVersion == expectedRowVersion);
}

/// <summary>The ownership lock and module 004's view of who can sign in: everyone, except those a test suspends.</summary>
internal sealed class FakeSignIn : IOwnershipLock, IActiveUserDirectory
{
    public HashSet<Guid> Suspended { get; } = [];

    public Task AcquireAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlySet<Guid>> ActiveAmongAsync(Guid organizationId, IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<Guid>>(userIds.Where(u => !Suspended.Contains(u)).ToHashSet());
}

internal sealed class FakeOrganizationCreator : IOrganizationCreator
{
    public int Created { get; private set; }

    public Guid LastId { get; private set; }

    public Task<Result<OrganizationDto>> CreatePlatformOrganizationAsync(string name, string primaryHostname, CancellationToken ct)
    {
        Created++;
        LastId = Guid.NewGuid();
        return Task.FromResult(Result.Success(new OrganizationDto(LastId, "platform", name, "Provisioning", primaryHostname, $"https://{primaryHostname}/", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)));
    }
}

internal sealed class FakeIdentity : IPlatformIdentityPort
{
    public List<(string Email, string Password)> Owners { get; } = [];

    public IReadOnlyList<string> OrganizationNames { get; private set; } = [];

    public Task<Result<Guid>> CreateOwnerAsync(Guid platformOrganizationId, string email, string displayName, string password, IReadOnlyList<string> organizationNames, CancellationToken ct)
    {
        Owners.Add((email, password));
        OrganizationNames = organizationNames;
        return Task.FromResult(Result.Success(Guid.NewGuid()));
    }

    public Task<IReadOnlyDictionary<Guid, string>> EmailsAsync(IReadOnlyList<Guid> userRefs, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, string>>(userRefs.ToDictionary(u => u, u => $"{u:N}@example.com"));

    public Task<Result<Guid>> InviteAsync(Guid platformOrganizationId, string email, CancellationToken ct) => Task.FromResult(Result.Success(Guid.NewGuid()));
}

internal sealed class FakeOwnerRoles : IPlatformOwnerRolePort
{
    public List<(Guid Organization, Guid User)> Granted { get; } = [];

    public Task GrantAsync(Guid platformOrganizationId, Guid userRef, CancellationToken ct)
    {
        Granted.Add((platformOrganizationId, userRef));
        return Task.CompletedTask;
    }
}

internal sealed class RecordingOutbox : IEventOutbox
{
    public List<EventEnvelope> Events { get; } = [];

    public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct)
    {
        Events.Add(envelope);
        return Task.CompletedTask;
    }
}

internal sealed class NoopUow : IUnitOfWork
{
    public List<string> Steps { get; } = [];

    public Task BeginAsync(CancellationToken ct) { Steps.Add("begin"); return Task.CompletedTask; }

    public Task CommitAsync(CancellationToken ct) { Steps.Add("commit"); return Task.CompletedTask; }

    public Task RollbackAsync(CancellationToken ct) { Steps.Add("rollback"); return Task.CompletedTask; }
}

/// <summary>Module 008's side of setup: accepts https addresses. The real rules are tested with module 008.</summary>
internal sealed class FakeSignInClients : IAdminSignInClientPort
{
    public bool AcceptsRedirectUris(IReadOnlyList<string> redirectUris) => redirectUris.Count > 0 && redirectUris.All(u => u.StartsWith("https://", StringComparison.Ordinal));

    public Task<ProvisionedClient> EnsureAsync(Guid organizationId, IReadOnlyList<string> redirectUris, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ProvisionedClient> EnsureForTenantAsync(Guid organizationId, string redirectUri, CancellationToken cancellationToken) => throw new NotSupportedException();
}

internal sealed class RecordingAudit : IAuditWriter
{
    public List<AuditRecord> Records { get; } = [];

    public Task WriteAsync(AuditRecord record, CancellationToken ct) { Records.Add(record); return Task.CompletedTask; }
}

internal sealed class TestActor(string type, Guid? id = null) : ICurrentActor
{
    public EventActor Actor { get; } = new(type, id ?? Guid.NewGuid());
}

internal sealed class TestCorrelation : ICorrelationContext
{
    public string Id => "corr-p";
}

internal sealed class TestClock : IClock
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    public DateTimeOffset UtcNow => Now;
}

internal sealed class PlatformCallerIs(bool yes) : IPlatformCaller
{
    public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(yes);
}

internal sealed class Permissions(params string[] allowed) : IPermissionAuthorizer
{
    public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(allowed.Contains(permission));
}

internal sealed class StepUp(bool ok) : IStepUpVerifier
{
    public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(ok);
}

internal sealed class Harness
{
    public Harness(bool withIdentity = true, bool withOwnerRoles = true, bool stepUp = true, string[]? permissions = null, string actorType = "platform_admin", string[]? signInRedirect = null, bool platformCaller = true)
    {
        var s = new ServiceCollection();
        s.AddSynvroCommands();
        s.AddSingleton<IPlatformCaller>(new PlatformCallerIs(platformCaller));
        s.AddSingleton<IPermissionAuthorizer>(new Permissions(permissions ?? ["platform.admin.manage", "platform.admin.read"]));
        s.AddSingleton<IStepUpVerifier>(new StepUp(stepUp));
        s.AddSingleton<IPlatformRepository>(Repository);
        s.AddSingleton<IOwnershipLock>(SignIn);
        s.AddSingleton<IActiveUserDirectory>(SignIn);
        s.AddSingleton<IOrganizationCreator>(Creator);
        if (withIdentity)
        {
            s.AddSingleton<IPlatformIdentityPort>(Identity);
        }

        if (withOwnerRoles)
        {
            s.AddSingleton<IPlatformOwnerRolePort>(OwnerRoles);
        }

        s.AddSingleton<IEventOutbox>(Outbox);
        s.AddSingleton(Uow);
        s.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<NoopUow>());
        s.AddSingleton(Audit);
        s.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<RecordingAudit>());
        s.AddSingleton<ICurrentActor>(new TestActor(actorType));
        s.AddSingleton<ICorrelationContext, TestCorrelation>();
        s.AddSingleton<IClock>(Clock);
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        s.AddSingleton(new PlatformOptions(AdminSignInRedirectUris: signInRedirect ?? ["https://console.example.test/callback"]));
        s.AddSingleton<IAdminSignInClientPort>(new FakeSignInClients());
        s.AddScoped<ICommandHandler<CompleteSetupCommand, SetupResult>, CompleteSetupHandler>();
        s.AddScoped<ICommandHandler<InvitePlatformAdminCommand, PlatformAdminDto>, InvitePlatformAdminHandler>();
        s.AddScoped<ICommandHandler<ResendPlatformAdminInvitationCommand, PlatformAdminDto>, ResendPlatformAdminInvitationHandler>();
        s.AddScoped<ICommandHandler<UpdatePlatformAdminCommand, PlatformAdminDto>, UpdatePlatformAdminHandler>();
        s.AddScoped<SetupTokenIssuer>();
        s.AddScoped<PlatformAdminQueries>();
        Provider = s.BuildServiceProvider();
        var scope = Provider.CreateScope();
        Bus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
        Issuer = scope.ServiceProvider.GetRequiredService<SetupTokenIssuer>();
        Queries = scope.ServiceProvider.GetRequiredService<PlatformAdminQueries>();
    }

    public IServiceProvider Provider { get; }

    public InMemoryPlatformRepository Repository { get; } = new();

    public FakeSignIn SignIn { get; } = new();

    public FakeOrganizationCreator Creator { get; } = new();

    public FakeIdentity Identity { get; } = new();

    public FakeOwnerRoles OwnerRoles { get; } = new();

    public RecordingOutbox Outbox { get; } = new();

    public NoopUow Uow { get; } = new();

    public RecordingAudit Audit { get; } = new();

    public TestClock Clock { get; } = new();

    public ICommandBus Bus { get; }

    public SetupTokenIssuer Issuer { get; }

    public PlatformAdminQueries Queries { get; }

    public PlatformAdmin SeedOwner(PlatformRole role = PlatformRole.PlatformOwner)
    {
        var admin = role == PlatformRole.PlatformOwner ? PlatformAdmin.FirstOwner(Guid.NewGuid()) : PlatformAdmin.Rehydrate(Guid.NewGuid(), Guid.NewGuid(), role, PlatformAdminStatus.Active, null, 1);
        Repository.Admins[admin.Id] = admin;
        Repository.SaveSetupStateAsync(Repository.State, Repository.PlatformOrganization ?? Guid.NewGuid(), default).GetAwaiter().GetResult();
        return admin;
    }
}
