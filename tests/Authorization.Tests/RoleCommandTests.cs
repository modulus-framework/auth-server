using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Application;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Tests;

public class RoleCommandTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid Admin = Guid.CreateVersion7();
    private static readonly Guid Target = Guid.CreateVersion7();

    private sealed class FakeActor : ICurrentActor { public EventActor Actor { get; } = new("user", Admin); }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current { get; } = new Ctx(new OrganizationId(Org), "acme", new Uri("https://acme.auth.localhost"));
    }

    private sealed class Directory(params string[] roles) : ISubjectRoleDirectory
    {
        public Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(roles);
    }

    private sealed class Custom : ICustomRoleStore
    {
        public List<RoleDefinition> Roles { get; } = [];
        public Task<IReadOnlyList<RoleDefinition>> ListAsync(Guid organizationId, CancellationToken ct) => Task.FromResult<IReadOnlyList<RoleDefinition>>(Roles.ToList());
    }

    private sealed class Writer(Custom custom) : IRoleWriter
    {
        public Task LockSubjectAsync(Guid organizationId, string subjectType, Guid subjectId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task HoldRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken) => Task.CompletedTask;

        public HashSet<(Guid Subject, string Role)> Assignments { get; } = [];
        /// <summary>The people who hold the owner role.</summary>
        public List<Guid> Holders { get; } = [Target, Guid.Parse("0192a000-0000-7000-8000-000000000002")];
        public bool NameTaken { get; set; }

        public Task<bool> AddRoleAsync(Guid organizationId, Guid roleId, string name, string? parentId, IReadOnlyCollection<string> permissions, CancellationToken ct)
        {
            if (NameTaken) { return Task.FromResult(false); }
            custom.Roles.Add(new RoleDefinition(roleId.ToString(), parentId, permissions.ToHashSet(StringComparer.Ordinal), BuiltIn: false));
            return Task.FromResult(true);
        }

        public Task<bool> AssignAsync(Guid organizationId, string subjectType, Guid subjectId, string roleRef, Guid assignedBy, CancellationToken ct) => Task.FromResult(Assignments.Add((subjectId, roleRef)));

        public Task<bool> UnassignAsync(Guid organizationId, string subjectType, Guid subjectId, string roleRef, CancellationToken ct) => Task.FromResult(Assignments.Remove((subjectId, roleRef)));

        public int Updates { get; private set; }

        public Task<RoleChange> UpdateRoleAsync(Guid organizationId, Guid roleId, string? name, IReadOnlyCollection<string>? permissions, bool setParent, Guid? parentId, int expectedVersion, CancellationToken ct)
        {
            Updates++;
            return Task.FromResult(RoleChange.Done);
        }

        public Task<RoleChange> DeleteRoleAsync(Guid organizationId, Guid roleId, CancellationToken ct) => Task.FromResult(RoleChange.Done);

        public Task<IReadOnlyList<Guid>> PersonHoldersAsync(Guid organizationId, string roleRef, CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>(Holders);
    }

    private sealed class SignIn : IOwnershipLock, IActiveUserDirectory
    {
        public HashSet<Guid> Suspended { get; } = [];

        public Task AcquireAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlySet<Guid>> ActiveAmongAsync(Guid organizationId, IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<Guid>>(userIds.Where(u => !Suspended.Contains(u)).ToHashSet());
    }

    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];
        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct) { Events.Add(envelope); return Task.CompletedTask; }
    }

    private sealed class Clock : IClock { public DateTimeOffset UtcNow { get; } = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero); }

    private sealed class Corr : ICorrelationContext { public string Id => "corr-az"; }

    private sealed class Rig
    {
        public Rig(params string[] actorRoles)
        {
            Store = new Custom();
            Writer = new Writer(Store);
            var held = new ActorPermissions(new FakeActor(), new Accessor(), new Directory(actorRoles), Store);
            Create = new CreateCustomRoleHandler(Writer, Store, held, new Accessor(), Outbox, new Clock(), new FakeActor(), new Corr());
            Assign = new AssignRoleHandler(Writer, Store, held, new Accessor(), Outbox, new Clock(), new FakeActor(), new Corr());
            Update = new UpdateCustomRoleHandler(Writer, held, new Accessor(), Outbox, new Clock(), new FakeActor(), new Corr());
            Unassign = new UnassignRoleHandler(Writer, new OwnerRemovalRule(Writer, SignIn, [SignIn]), new Accessor(), Outbox, new Clock(), new FakeActor(), new Corr());
        }

        public Custom Store { get; }
        public Writer Writer { get; }
        public SignIn SignIn { get; } = new();
        public Outbox Outbox { get; } = new();
        public CreateCustomRoleHandler Create { get; }
        public AssignRoleHandler Assign { get; }
        public UnassignRoleHandler Unassign { get; }
        public UpdateCustomRoleHandler Update { get; }
    }

    // FR-AZ-001: an organization admin creates a custom role from catalogue permissions it holds; the event carries ids only.
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_custom_role_is_created_and_announced()
    {
        var rig = new Rig("organization-admin");
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand("Support", null, ["user.read"], null), default);

        Assert.True(result.IsSuccess);
        Assert.Equal("Support", result.Value.Name);
        var evt = Assert.Single(rig.Outbox.Events);
        Assert.Equal(AuthorizationEventTypes.RoleCreated, evt.Type);
        Assert.Equal(Org, evt.OrganizationId!.Value.Value);
    }

    // AS-AZ-04 / BR-019: nobody grants what they do not hold (custom role).
    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("AS", "AS-AZ-04")]
    public async Task A_custom_role_cannot_contain_a_permission_the_actor_lacks()
    {
        var rig = new Rig("auditor");
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand("Sneaky", null, ["user.suspend"], null), default);

        Assert.Equal("authz.grant_ceiling", result.Error.Code);
        Assert.Empty(rig.Store.Roles);
        Assert.Empty(rig.Outbox.Events);
    }

    // FR-AZ-001: inheriting from a parent counts as granting the parent's permissions.
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_parent_role_is_subject_to_the_grant_ceiling_too()
    {
        var rig = new Rig("auditor");
        var parent = Guid.NewGuid().ToString();
        rig.Store.Roles.Add(new RoleDefinition(parent, null, new HashSet<string> { "user.suspend" }, BuiltIn: false));
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand("Child", parent, [], null), default);

        Assert.Equal("authz.grant_ceiling", result.Error.Code);
    }

    // FR-AZ-001: editing a role cannot be used to grant more than the editor holds (AB-14).
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task Updating_a_role_is_subject_to_the_grant_ceiling_and_never_edits_built_in_roles()
    {
        var rig = new Rig("auditor");
        var id = Guid.NewGuid().ToString();
        rig.Store.Roles.Add(new RoleDefinition(id, null, new HashSet<string> { "user.read" }, BuiltIn: false));

        Assert.Equal("authz.grant_ceiling", (await rig.Update.HandleAsync(new UpdateCustomRoleCommand(id, null, ["user.suspend"], 1), default)).Error.Code);
        Assert.Equal("role.built_in_immutable", (await rig.Update.HandleAsync(new UpdateCustomRoleCommand("auditor", "x", null, 1), default)).Error.Code);
        Assert.Equal("role.patch_empty", (await rig.Update.HandleAsync(new UpdateCustomRoleCommand(id, null, null, 1), default)).Error.Code);
        Assert.Equal("role.if_match_required", (await rig.Update.HandleAsync(new UpdateCustomRoleCommand(id, "x", null), default)).Error.Code);
        Assert.Equal(0, rig.Writer.Updates);
        Assert.Empty(rig.Outbox.Events);
    }

    [Theory]
    [Trait("FR", "FR-AZ-001")]
    [InlineData("", "role.name_invalid")]
    [InlineData("   ", "role.name_invalid")]
    public async Task A_blank_name_is_rejected(string name, string code)
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand(name, null, [], null), default);
        Assert.Equal(code, result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task An_unknown_permission_is_rejected()
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand("X", null, ["made.up"], null), default);
        Assert.Equal("role.unknown_permission", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_custom_role_cannot_contain_platform_permissions()
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand("X", null, ["platform.stats.read"], null), default);
        Assert.Equal("role.unknown_permission", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_built_in_role_cannot_be_a_parent()
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand("X", "auditor", [], null), default);
        Assert.Equal("role.parent_not_found", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_missing_parent_is_rejected()
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand("X", Guid.NewGuid().ToString(), [], null), default);
        Assert.Equal("role.parent_not_found", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_duplicate_name_is_a_conflict()
    {
        var rig = new Rig("organization-owner");
        rig.Writer.NameTaken = true;
        var result = await rig.Create.HandleAsync(new CreateCustomRoleCommand("Dup", null, [], null), default);
        Assert.Equal("role.name_taken", result.Error.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
    }

    // FR-AZ-001: assign a built-in role; assigning twice is idempotent and announces once.
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_role_is_assigned_once()
    {
        var rig = new Rig("organization-owner");
        var cmd = new AssignRoleCommand(Target, "auditor", null);

        Assert.True((await rig.Assign.HandleAsync(cmd, default)).IsSuccess);
        Assert.True((await rig.Assign.HandleAsync(cmd, default)).IsSuccess);

        Assert.Single(rig.Writer.Assignments);
        var evt = Assert.Single(rig.Outbox.Events);
        Assert.Equal(AuthorizationEventTypes.RoleAssigned, evt.Type);
    }

    // AS-AZ-04: an admin cannot hand out organization-owner without holding its permissions.
    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("AS", "AS-AZ-04")]
    public async Task Assigning_a_role_above_the_actor_is_refused()
    {
        var rig = new Rig("security-admin");
        var result = await rig.Assign.HandleAsync(new AssignRoleCommand(Target, "organization-owner", null), default);

        Assert.Equal("authz.grant_ceiling", result.Error.Code);
        Assert.Empty(rig.Writer.Assignments);
    }

    [Theory]
    [Trait("FR", "FR-AZ-001")]
    [InlineData("platform-owner")]
    [InlineData("platform-admin")]
    public async Task Platform_roles_cannot_be_assigned_in_an_organization(string role)
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Assign.HandleAsync(new AssignRoleCommand(Target, role, null), default);
        Assert.Equal("role.not_assignable", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task An_unknown_role_is_not_found()
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Assign.HandleAsync(new AssignRoleCommand(Target, Guid.NewGuid().ToString(), null), default);
        Assert.Equal("role.not_found", result.Error.Code);
        Assert.Equal(ErrorKind.NotFound, result.Error.Kind);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task An_empty_subject_is_rejected()
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Assign.HandleAsync(new AssignRoleCommand(Guid.Empty, "auditor", null), default);
        Assert.Equal("role.assignment_invalid", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task A_custom_role_can_be_assigned()
    {
        var rig = new Rig("organization-owner");
        var role = (await rig.Create.HandleAsync(new CreateCustomRoleCommand("Support", null, ["user.read"], null), default)).Value;
        var result = await rig.Assign.HandleAsync(new AssignRoleCommand(Target, role.Id, null), default);
        Assert.True(result.IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task Unassigning_removes_the_assignment_and_announces()
    {
        var rig = new Rig("organization-owner");
        await rig.Assign.HandleAsync(new AssignRoleCommand(Target, "auditor", null), default);
        rig.Outbox.Events.Clear();

        var result = await rig.Unassign.HandleAsync(new UnassignRoleCommand(Target, "auditor"), default);

        Assert.True(result.IsSuccess);
        Assert.Empty(rig.Writer.Assignments);
        Assert.Equal(AuthorizationEventTypes.RoleUnassigned, Assert.Single(rig.Outbox.Events).Type);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task Unassigning_a_missing_assignment_is_not_found()
    {
        var rig = new Rig("organization-owner");
        var result = await rig.Unassign.HandleAsync(new UnassignRoleCommand(Target, "auditor"), default);
        Assert.Equal("role.assignment_not_found", result.Error.Code);
    }

    // The organization must always keep an owner.
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public async Task The_last_organization_owner_cannot_be_unassigned()
    {
        var rig = new Rig("organization-owner");
        rig.Writer.Assignments.Add((Target, "organization-owner"));
        rig.Writer.Holders.RemoveAll(h => h != Target);

        var result = await rig.Unassign.HandleAsync(new UnassignRoleCommand(Target, "organization-owner"), default);

        Assert.Equal("owner.last_owner", result.Error.Code);
        Assert.Single(rig.Writer.Assignments);
    }

    // Owner decision 2026-11-25: a second owner who cannot sign in does not make the first one dispensable.
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-12")]
    public async Task The_owner_role_cannot_be_removed_when_every_other_owner_is_unable_to_sign_in()
    {
        var rig = new Rig("organization-owner");
        rig.Writer.Assignments.Add((Target, "organization-owner"));
        rig.SignIn.Suspended.UnionWith(rig.Writer.Holders.Where(h => h != Target));

        var result = await rig.Unassign.HandleAsync(new UnassignRoleCommand(Target, "organization-owner"), default);

        Assert.Equal("owner.last_owner", result.Error?.Code);
        Assert.Single(rig.Writer.Assignments);
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public void Role_commands_are_guarded_audited_and_need_step_up()
    {
        var create = new CreateCustomRoleCommand("a", null, [], null);
        var assign = new AssignRoleCommand(Target, "auditor", null);
        var unassign = new UnassignRoleCommand(Target, "auditor");

        Assert.Equal("role.manage", ((IPermissionGuarded)create).Permission);
        Assert.Equal("role.assign", ((IPermissionGuarded)assign).Permission);
        Assert.Equal("role.assign", ((IPermissionGuarded)unassign).Permission);
        Assert.All<object>([create, assign, unassign], c => Assert.True(c is IAuditedCommand && c is IRequiresStepUp));
    }
}
