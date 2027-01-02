using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Tests;

/// <summary>Owner decision 2026-11-25 (gap G-17): ending another user's access needs a step-up, and nobody can disable the last owner who can still sign in.</summary>
public class UserLifecycleProtectionTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid Target = Guid.CreateVersion7();
    private static readonly Guid Other = Guid.CreateVersion7();

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current { get; } = new Ctx(new OrganizationId(Org), "acme", new Uri("https://acme.auth.localhost"));
    }

    private sealed class Store : IUserStore
    {
        public Task<bool> IsAwaitingApprovalAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<bool> HasPasswordAsync(Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RequirePasswordChangeAsync(Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public UserStatus Status { get; set; } = UserStatus.Active;

        public List<UserStatus> Written { get; } = [];

        public Task<User?> FindAsync(Guid userId, CancellationToken ct) => Task.FromResult<User?>(User.Create(Org, "ada", "Ada", true).Value with { Status = Status });

        public Task SetStatusAsync(Guid userId, UserStatus status, string reason, CancellationToken ct)
        {
            Written.Add(status);
            return Task.CompletedTask;
        }

        public Task<bool> UnlockAsync(Guid userId, string reason, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> AddAsync(NewUser user, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> AddInPlatformScopeAsync(NewUser user, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> UpdateProfileAsync(Guid userId, int expectedVersion, string? displayName, string? locale, string? timezone, string attributesJson, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Owners : IOwnershipLock, IOrganizationOwnerDirectory, IPlatformOwnerDirectory, IActiveUserDirectory
    {
        public List<Guid> OfOrganization { get; } = [];

        public List<Guid> OfPlatform { get; } = [];

        public HashSet<Guid> Active { get; } = [Target, Other];

        public bool Locked { get; private set; }

        public Task AcquireAsync(CancellationToken ct)
        {
            Locked = true;
            return Task.CompletedTask;
        }

        Task<IReadOnlyList<Guid>> IOrganizationOwnerDirectory.UserOwnersAsync(Guid organizationId, CancellationToken ct)
        {
            Assert.True(Locked, "owners must be read after the lock");
            return Task.FromResult<IReadOnlyList<Guid>>(OfOrganization);
        }

        Task<IReadOnlyList<Guid>> IPlatformOwnerDirectory.OwnersAsync(Guid organizationId, CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>(OfPlatform);

        public Task<IReadOnlySet<Guid>> ActiveAmongAsync(Guid organizationId, IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<Guid>>(userIds.Where(Active.Contains).ToHashSet());
    }

    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];

        public Task EnqueueAsync(EventEnvelope e, CancellationToken ct)
        {
            Events.Add(e);
            return Task.CompletedTask;
        }
    }

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);
    }

    private sealed class Corr : ICorrelationContext
    {
        public string Id => "corr-lifecycle";
    }

    private readonly Store _store = new();
    private readonly Owners _owners = new();
    private readonly Outbox _outbox = new();

    private UserStatusHandlers Handlers(bool withOrganizationOwners = true) =>
        new(_store, new Accessor(), _outbox, new Clock(), new Admin(), new Corr(), new LastOwnerGuard(_owners, withOrganizationOwners ? [_owners] : [], [_owners], _owners));

    private static readonly Dictionary<string, Func<UserStatusHandlers, Task<Result<UserStatusDto>>>> Disabling = new()
    {
        ["suspend"] = h => h.HandleAsync(new SuspendUserCommand(Target, "reason"), default),
        ["deactivate"] = h => h.HandleAsync(new DeactivateUserCommand(Target, "reason"), default),
        ["archive"] = h => h.HandleAsync(new ArchiveUserCommand(Target, "reason"), default),
    };

    [Theory]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-18")]
    [InlineData(typeof(SuspendUserCommand), true)]
    [InlineData(typeof(DeactivateUserCommand), true)]
    [InlineData(typeof(ArchiveUserCommand), true)]
    [InlineData(typeof(UnlockUserCommand), true)]
    [InlineData(typeof(RequirePasswordChangeCommand), true)]
    [InlineData(typeof(ReactivateUserCommand), false)]
    [InlineData(typeof(RestoreUserCommand), false)]
    public void Ending_access_and_unlocking_need_a_step_up(Type command, bool needed) =>
        Assert.Equal(needed, typeof(IRequiresStepUp).IsAssignableFrom(command));

    [Theory]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-19")]
    [InlineData("suspend")]
    [InlineData("deactivate")]
    [InlineData("archive")]
    public async Task The_only_organization_owner_who_can_sign_in_cannot_be_disabled(string action)
    {
        _owners.OfOrganization.AddRange([Target, Other]);
        _owners.Active.Remove(Other); // the second owner exists but cannot sign in

        var result = await Disabling[action](Handlers());

        Assert.Equal("owner.last_owner", result.Error?.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error!.Kind);
        Assert.Empty(_store.Written);
        Assert.Empty(_outbox.Events);
    }

    [Theory]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-19")]
    [InlineData("suspend")]
    [InlineData("deactivate")]
    [InlineData("archive")]
    public async Task The_only_platform_owner_cannot_be_disabled_even_when_the_organization_has_another_owner(string action)
    {
        _owners.OfOrganization.AddRange([Target, Other]);
        _owners.OfPlatform.Add(Target);

        var result = await Disabling[action](Handlers());

        Assert.Equal("owner.last_owner", result.Error?.Code);
        Assert.Empty(_store.Written);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-19")]
    public async Task An_owner_can_be_suspended_while_another_one_can_sign_in_and_so_can_anyone_who_is_no_owner()
    {
        _owners.OfOrganization.AddRange([Target, Other]);
        _owners.OfPlatform.AddRange([Target, Other]);
        Assert.True((await Disabling["suspend"](Handlers())).IsSuccess);

        _owners.OfOrganization.Clear();
        _owners.OfPlatform.Clear();
        _owners.OfOrganization.Add(Other);
        Assert.True((await Disabling["suspend"](Handlers())).IsSuccess);
        Assert.Equal([UserStatus.Suspended, UserStatus.Suspended], _store.Written);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-19")]
    public async Task An_owner_who_already_cannot_sign_in_can_be_archived()
    {
        _store.Status = UserStatus.Suspended;
        _owners.OfOrganization.Add(Target);
        _owners.Active.Clear();

        Assert.True((await Disabling["archive"](Handlers())).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-19")]
    public async Task Without_the_authorization_module_nobody_active_is_disabled()
    {
        var result = await Disabling["suspend"](Handlers(withOrganizationOwners: false));

        Assert.Equal(ErrorKind.Unavailable, result.Error?.Kind);
        Assert.Empty(_store.Written);
    }
}
