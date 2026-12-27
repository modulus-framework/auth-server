using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Domain;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.Authorization.Application.Roles;

/// <summary>Write port for custom roles and assignments. Runs inside the unit of work of the command, so RLS applies and the audit event commits with the change.</summary>
public interface IRoleWriter
{
    /// <summary>Holds other replacements of this subject's roles until the current unit of work ends.</summary>
    Task LockSubjectAsync(Guid organizationId, string subjectType, Guid subjectId, CancellationToken cancellationToken);

    /// <summary>Keeps these custom roles of the organization from being deleted until the current unit of work ends.</summary>
    Task HoldRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken);

    /// <summary>Adds a custom role; false when the name is already used in this organization.</summary>
    Task<bool> AddRoleAsync(Guid organizationId, Guid roleId, string name, string? parentId, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the name, the permission set (null leaves it) and, when <paramref name="setParent"/>, the parent (null parent = none), only while the row still has <paramref name="expectedVersion"/>
    /// (<see cref="RoleChange.Stale"/> otherwise). <see cref="RoleChange.NotFound"/> for a role of another organization or none.
    /// </summary>
    Task<RoleChange> UpdateRoleAsync(Guid organizationId, Guid roleId, string? name, IReadOnlyCollection<string>? permissions, bool setParent, Guid? parentId, int expectedVersion, CancellationToken cancellationToken);

    /// <summary>Deletes a custom role unless it is assigned or is the parent of another role (<see cref="RoleChange.InUse"/>).</summary>
    Task<RoleChange> DeleteRoleAsync(Guid organizationId, Guid roleId, CancellationToken cancellationToken);

    /// <summary>Adds an assignment for a user or a client (<paramref name="subjectType"/>); false when it already exists.</summary>
    Task<bool> AssignAsync(Guid organizationId, string subjectType, Guid subjectId, string roleRef, Guid assignedBy, CancellationToken cancellationToken);

    /// <summary>Removes a user assignment; false when it did not exist.</summary>
    Task<bool> UnassignAsync(Guid organizationId, string subjectType, Guid subjectId, string roleRef, CancellationToken cancellationToken);

    /// <summary>The subjects holding the role other than service clients, with their rows locked, read in the current unit of work. A service client never counts: an organization must keep a human owner.</summary>
    Task<IReadOnlyList<Guid>> PersonHoldersAsync(Guid organizationId, string roleRef, CancellationToken cancellationToken);
}

public enum RoleChange
{
    Done,
    NotFound,
    NameTaken,
    InUse,
    Stale,
}

/// <summary>The permissions the current actor effectively holds in the current organization (grant-ceiling input, AB-14).</summary>
public sealed class ActorPermissions(ICurrentActor actor, IOrganizationContextAccessor context, ISubjectRoleDirectory directory, ICustomRoleStore customRoles, IRegisteredPermissionReader? registry = null)
{
    public async Task<(RoleSet Roles, IReadOnlySet<string> Held)> ResolveAsync(CancellationToken cancellationToken)
    {
        var organizationId = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var registered = registry is null ? null : await registry.KeysAsync(organizationId, cancellationToken);
        var roles = RoleSet.WithBuiltIns(await customRoles.ListAsync(organizationId, cancellationToken), registered);
        var held = actor.Actor.Id is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : roles.EffectivePermissions(await directory.RoleIdsAsync(organizationId, actor.Actor, cancellationToken));
        return (roles, held);
    }
}

internal static class RoleEvents
{
    public static Task PublishAsync(IEventOutbox outbox, string type, object data, Guid organizationId, ICorrelationContext correlation, ICurrentActor actor, IClock clock, CancellationToken ct) =>
        outbox.EnqueueAsync(EventEnvelope.Create(type, new OrganizationId(organizationId), correlation.Id, actor.Actor, data, clock), ct);

    public static Guid Org(IOrganizationContextAccessor context) => (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
}

/// <summary>FR-AZ-001: create a custom role. Catalogue permissions only, within the actor's own permissions (grant ceiling), acyclic hierarchy at most 5 deep.</summary>
public sealed record CreateCustomRoleCommand(string? Name, string? ParentId, IReadOnlyList<string>? Permissions, string? IdempotencyKey)
    : ICommand<RoleDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<RoleDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "role.manage";

    string IAuditedCommand.AuditAction => "role.create";

    AuditDetails IAuditedCommand<RoleDto>.Audit(RoleDto response, OrganizationId? organization) => AuditDetails.OnRole(response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateCustomRoleHandler(
    IRoleWriter writer,
    ICustomRoleStore customRoles,
    ActorPermissions actorPermissions,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<CreateCustomRoleCommand, RoleDto>
{
    public async Task<Result<RoleDto>> HandleAsync(CreateCustomRoleCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var name = command.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 80)
        {
            return Result.Failure<RoleDto>(Error.Validation("role.name_invalid", "A role name is 1 to 80 characters."));
        }

        var permissions = (command.Permissions ?? []).Distinct(StringComparer.Ordinal).ToList();
        var organizationId = RoleEvents.Org(context);
        _ = customRoles; // roles are read through ActorPermissions so both views are the same set
        var (roles, held) = await actorPermissions.ResolveAsync(cancellationToken);
        var known = CustomRoleRules.ValidatePermissions(permissions, roles.Registered);
        if (known.IsFailure)
        {
            return Result.Failure<RoleDto>(known.Error);
        }

        var roleId = Guid.CreateVersion7();
        if (command.ParentId is not null && !Guid.TryParse(command.ParentId, out _))
        {
            return Result.Failure<RoleDto>(Error.Validation("role.parent_not_found", "The parent must be a custom role of this organization."));
        }

        var parent = roles.ValidateParent(roleId.ToString(), command.ParentId);
        if (parent.IsFailure)
        {
            return Result.Failure<RoleDto>(parent.Error);
        }

        var ceiling = GrantCeiling.Check(held, permissions.Concat(command.ParentId is null ? [] : roles.EffectivePermissions([command.ParentId])), roles.Registered);
        if (ceiling.IsFailure)
        {
            return Result.Failure<RoleDto>(ceiling.Error);
        }

        if (!await writer.AddRoleAsync(organizationId, roleId, name, command.ParentId, permissions, cancellationToken))
        {
            return Result.Failure<RoleDto>(Error.Conflict("role.name_taken", "A role with this name already exists."));
        }

        await RoleEvents.PublishAsync(outbox, AuthorizationEventTypes.RoleCreated, new RoleCreated(roleId.ToString(), command.ParentId), organizationId, correlation, actor, clock, cancellationToken);
        return Result.Success(new RoleDto(roleId.ToString(), name, command.ParentId, permissions));
    }
}

/// <summary>FR-AZ-001: assign a role to a user in the organization. Idempotent; the grant ceiling applies to the role's effective permissions.</summary>
public sealed record AssignRoleCommand(Guid SubjectId, string? RoleRef, string? IdempotencyKey, string SubjectType = "user")
    : ICommand<RoleAssignmentDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<RoleAssignmentDto>
{
    string IPermissionGuarded.Permission => "role.assign";

    string IAuditedCommand.AuditAction => "role.assign";

    AuditDetails IAuditedCommand<RoleAssignmentDto>.Audit(RoleAssignmentDto response, OrganizationId? organization) => AuditDetails.On(SubjectType, SubjectId, [response.RoleRef]);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => SubjectType is "user" or "client" ? AuditDetails.On(SubjectType, SubjectId) : AuditDetails.NoTarget;
}

public sealed class AssignRoleHandler(
    IRoleWriter writer,
    ICustomRoleStore customRoles,
    ActorPermissions actorPermissions,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<AssignRoleCommand, RoleAssignmentDto>
{
    public async Task<Result<RoleAssignmentDto>> HandleAsync(AssignRoleCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.SubjectId == Guid.Empty || string.IsNullOrWhiteSpace(command.RoleRef) || command.SubjectType is not ("user" or "client") || actor.Actor.Id is not { } by)
        {
            return Result.Failure<RoleAssignmentDto>(Error.Validation("role.assignment_invalid", "A user and a role are required."));
        }

        if (command.RoleRef.StartsWith("platform-", StringComparison.Ordinal))
        {
            return Result.Failure<RoleAssignmentDto>(Error.Validation("role.not_assignable", "Platform roles are assigned through platform administrators."));
        }

        if (command.RoleRef == PermissionCatalogue.UnitAdminRole)
        {
            return Result.Failure<RoleAssignmentDto>(Error.Validation("role.not_assignable", "The unit administrator role is held in a unit: make the person a unit-admin member of it."));
        }

        _ = customRoles;
        var (roles, held) = await actorPermissions.ResolveAsync(cancellationToken);
        if (!roles.Contains(command.RoleRef))
        {
            return Result.Failure<RoleAssignmentDto>(Error.NotFound("role.not_found", "No such role."));
        }

        var ceiling = GrantCeiling.Check(held, roles.EffectivePermissions([command.RoleRef]), roles.Registered);
        if (ceiling.IsFailure)
        {
            return Result.Failure<RoleAssignmentDto>(ceiling.Error);
        }

        var organizationId = RoleEvents.Org(context);
        if (await writer.AssignAsync(organizationId, command.SubjectType, command.SubjectId, command.RoleRef, by, cancellationToken))
        {
            await RoleEvents.PublishAsync(outbox, AuthorizationEventTypes.RoleAssigned, new RoleAssigned(command.SubjectId, command.RoleRef), organizationId, correlation, actor, clock, cancellationToken);
        }

        return Result.Success(new RoleAssignmentDto(command.SubjectId, command.RoleRef));
    }
}

/// <summary>Whether removing the owner role from a person would leave the organization without an owner who can sign in. Only <c>Active</c> users count (owner decision 2026-11-25).</summary>
public sealed class OwnerRemovalRule(IRoleWriter writer, IOwnershipLock ownership, IEnumerable<IActiveUserDirectory> users)
{
    public async Task<Result> CheckAsync(Guid organizationId, Guid subjectId, CancellationToken cancellationToken)
    {
        if (users.FirstOrDefault() is not { } directory)
        {
            return Result.Failure(Error.Unavailable("owner.check_unavailable", "Ownership cannot be checked now, so the role was not removed."));
        }

        await ownership.AcquireAsync(cancellationToken);
        var holders = await writer.PersonHoldersAsync(organizationId, UnassignRoleHandler.OwnerRole, cancellationToken);
        if (!holders.Contains(subjectId))
        {
            return Result.Success();
        }

        var others = holders.Where(h => h != subjectId).ToArray();
        return others.Length > 0 && (await directory.ActiveAmongAsync(organizationId, others, cancellationToken)).Count > 0
            ? Result.Success()
            : Result.Failure(Error.Conflict("owner.last_owner", "The organization must keep at least one owner who can sign in."));
    }
}

/// <summary>FR-AZ-001: remove a user's role assignment. The last <c>organization-owner</c> cannot be removed (409 <c>owner.last_owner</c>).</summary>
public sealed record UnassignRoleCommand(Guid SubjectId, string? RoleRef, string SubjectType = "user")
    : ICommand<RoleAssignmentDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<RoleAssignmentDto>
{
    string IPermissionGuarded.Permission => "role.assign";

    string IAuditedCommand.AuditAction => "role.unassign";

    AuditDetails IAuditedCommand<RoleAssignmentDto>.Audit(RoleAssignmentDto response, OrganizationId? organization) => AuditDetails.On(SubjectType, SubjectId, [response.RoleRef]);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => SubjectType is "user" or "client" ? AuditDetails.On(SubjectType, SubjectId) : AuditDetails.NoTarget;
}

public sealed class UnassignRoleHandler(
    IRoleWriter writer,
    OwnerRemovalRule ownerRemoval,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<UnassignRoleCommand, RoleAssignmentDto>
{
    public const string OwnerRole = "organization-owner";

    public async Task<Result<RoleAssignmentDto>> HandleAsync(UnassignRoleCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.SubjectId == Guid.Empty || string.IsNullOrWhiteSpace(command.RoleRef) || command.SubjectType is not ("user" or "client"))
        {
            return Result.Failure<RoleAssignmentDto>(Error.Validation("role.assignment_invalid", "A user or client and a role are required."));
        }

        var organizationId = RoleEvents.Org(context);
        if (command.RoleRef == OwnerRole && command.SubjectType != "client"
            && await ownerRemoval.CheckAsync(organizationId, command.SubjectId, cancellationToken) is { IsFailure: true } refused)
        {
            return Result.Failure<RoleAssignmentDto>(refused.Error);
        }

        if (!await writer.UnassignAsync(organizationId, command.SubjectType, command.SubjectId, command.RoleRef, cancellationToken))
        {
            return Result.Failure<RoleAssignmentDto>(Error.NotFound("role.assignment_not_found", "No such assignment."));
        }

        await RoleEvents.PublishAsync(outbox, AuthorizationEventTypes.RoleUnassigned, new RoleUnassigned(command.SubjectId, command.RoleRef), organizationId, correlation, actor, clock, cancellationToken);
        return Result.Success(new RoleAssignmentDto(command.SubjectId, command.RoleRef));
    }
}

/// <summary>FR-AZ-001: change the name, the permissions and/or the parent of a custom role (absent = unchanged; <c>ParentGiven</c> with a null parent removes it). <c>IfMatch</c> is the ETag (row version) the caller read: missing 422, stale 409. Built-in roles are immutable; the grant ceiling applies to the resulting permissions.</summary>
public sealed record UpdateCustomRoleCommand(string RoleId, string? Name, IReadOnlyList<string>? Permissions, int? IfMatch = null, bool ParentGiven = false, string? ParentId = null)
    : ICommand<RoleRefDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<RoleRefDto>
{
    string IPermissionGuarded.Permission => "role.manage";

    string IAuditedCommand.AuditAction => "role.update";

    AuditDetails IAuditedCommand<RoleRefDto>.Audit(RoleRefDto response, OrganizationId? organization) => AuditDetails.OnRole(response.RoleId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => Guid.TryParse(RoleId, out var id) ? AuditDetails.On("role", id) : AuditDetails.NoTarget;
}

public sealed class UpdateCustomRoleHandler(
    IRoleWriter writer,
    ActorPermissions actorPermissions,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<UpdateCustomRoleCommand, RoleRefDto>
{
    public async Task<Result<RoleRefDto>> HandleAsync(UpdateCustomRoleCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (roles, held) = await actorPermissions.ResolveAsync(cancellationToken);
        if (PermissionCatalogue.BuiltInRolePermissions.ContainsKey(command.RoleId))
        {
            return Result.Failure<RoleRefDto>(Error.Conflict("role.built_in_immutable", "Built-in roles cannot be edited."));
        }

        if (!Guid.TryParse(command.RoleId, out var roleId) || !roles.Contains(command.RoleId))
        {
            return Result.Failure<RoleRefDto>(Error.NotFound("role.not_found", "No such role."));
        }

        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<RoleRefDto>(Error.Validation("role.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        if (command.Name is null && command.Permissions is null && !command.ParentGiven)
        {
            return Result.Failure<RoleRefDto>(Error.Validation("role.patch_empty", "Give a name, permissions or a parent to change."));
        }

        var name = command.Name?.Trim();
        if (name is not null && (name.Length is 0 or > 80))
        {
            return Result.Failure<RoleRefDto>(Error.Validation("role.name_invalid", "A role name is 1 to 80 characters."));
        }

        List<string>? permissions = command.Permissions?.Distinct(StringComparer.Ordinal).ToList();
        if (permissions is not null)
        {
            var known = CustomRoleRules.ValidatePermissions(permissions, roles.Registered);
            if (known.IsFailure)
            {
                return Result.Failure<RoleRefDto>(known.Error);
            }

            var ceiling = GrantCeiling.Check(held, permissions, roles.Registered);
            if (ceiling.IsFailure)
            {
                return Result.Failure<RoleRefDto>(ceiling.Error);
            }
        }

        Guid? parent = null;
        if (command.ParentGiven && command.ParentId is not null)
        {
            if (!Guid.TryParse(command.ParentId, out var parsed))
            {
                return Result.Failure<RoleRefDto>(Error.Validation("role.parent_not_found", "The parent must be a custom role of this organization."));
            }

            parent = parsed;
            var valid = roles.ValidateParent(command.RoleId, command.ParentId);
            if (valid.IsFailure)
            {
                return Result.Failure<RoleRefDto>(valid.Error);
            }

            var parentCeiling = GrantCeiling.Check(held, roles.EffectivePermissions([command.ParentId]), roles.Registered);
            if (parentCeiling.IsFailure)
            {
                return Result.Failure<RoleRefDto>(parentCeiling.Error);
            }
        }

        var organizationId = RoleEvents.Org(context);
        switch (await writer.UpdateRoleAsync(organizationId, roleId, name, permissions, command.ParentGiven, parent, expected, cancellationToken))
        {
            case RoleChange.NotFound:
                return Result.Failure<RoleRefDto>(Error.NotFound("role.not_found", "No such role."));
            case RoleChange.NameTaken:
                return Result.Failure<RoleRefDto>(Error.Conflict("role.name_taken", "A role with this name already exists."));
            case RoleChange.Stale:
                return Result.Failure<RoleRefDto>(Error.Conflict("role.stale_version", "The role was changed by someone else; reload and retry."));
        }

        var fields = new List<string>();
        if (name is not null) { fields.Add("name"); }
        if (permissions is not null) { fields.Add("permissions"); }
        if (command.ParentGiven) { fields.Add("parent"); }
        await RoleEvents.PublishAsync(outbox, AuthorizationEventTypes.RoleUpdated, new RoleUpdated(command.RoleId, fields), organizationId, correlation, actor, clock, cancellationToken);
        return Result.Success(new RoleRefDto(command.RoleId));
    }
}

/// <summary>FR-AZ-001: delete a custom role. Refused (409 <c>role.in_use</c>) while anyone holds it or another role inherits from it.</summary>
public sealed record DeleteCustomRoleCommand(string RoleId)
    : ICommand<RoleRefDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<RoleRefDto>
{
    string IPermissionGuarded.Permission => "role.manage";

    string IAuditedCommand.AuditAction => "role.delete";

    AuditDetails IAuditedCommand<RoleRefDto>.Audit(RoleRefDto response, OrganizationId? organization) => AuditDetails.OnRole(response.RoleId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => Guid.TryParse(RoleId, out var id) ? AuditDetails.On("role", id) : AuditDetails.NoTarget;
}

public sealed class DeleteCustomRoleHandler(
    IRoleWriter writer,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<DeleteCustomRoleCommand, RoleRefDto>
{
    public async Task<Result<RoleRefDto>> HandleAsync(DeleteCustomRoleCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (PermissionCatalogue.BuiltInRolePermissions.ContainsKey(command.RoleId))
        {
            return Result.Failure<RoleRefDto>(Error.Conflict("role.built_in_immutable", "Built-in roles cannot be deleted."));
        }

        if (!Guid.TryParse(command.RoleId, out var roleId))
        {
            return Result.Failure<RoleRefDto>(Error.NotFound("role.not_found", "No such role."));
        }

        var organizationId = RoleEvents.Org(context);
        switch (await writer.DeleteRoleAsync(organizationId, roleId, cancellationToken))
        {
            case RoleChange.NotFound:
                return Result.Failure<RoleRefDto>(Error.NotFound("role.not_found", "No such role."));
            case RoleChange.InUse:
                return Result.Failure<RoleRefDto>(Error.Conflict("role.in_use", "The role is assigned or is the parent of another role."));
        }

        await RoleEvents.PublishAsync(outbox, AuthorizationEventTypes.RoleDeleted, new RoleDeleted(command.RoleId), organizationId, correlation, actor, clock, cancellationToken);
        return Result.Success(new RoleRefDto(command.RoleId));
    }
}

/// <summary>
/// FR-AZ-001 <c>putRoleAssignments</c>: makes the organization roles of one user or client exactly the given set, in <b>one transaction</b>: either every addition and removal applies, or none.
/// The same rules as the single commands hold: platform roles are not assignable, roles must exist, the grant ceiling applies to every added role, and the last owner stays (409).
/// </summary>
public sealed record ReplaceRoleAssignmentsCommand(string SubjectType, Guid SubjectId, IReadOnlyList<string> RoleRefs, string? IfMatch = null)
    : ICommand<IReadOnlyList<RoleAssignmentDto>>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<IReadOnlyList<RoleAssignmentDto>>
{
    string IPermissionGuarded.Permission => "role.assign";

    string IAuditedCommand.AuditAction => "role.assignments.replace";

    AuditDetails IAuditedCommand<IReadOnlyList<RoleAssignmentDto>>.Audit(IReadOnlyList<RoleAssignmentDto> response, OrganizationId? organization) => AuditDetails.On(SubjectType, SubjectId, [.. response.Select(a => a.RoleRef)]);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => SubjectType is "user" or "client" ? AuditDetails.On(SubjectType, SubjectId) : AuditDetails.NoTarget;
}

public sealed class ReplaceRoleAssignmentsHandler(
    IRoleWriter writer,
    OwnerRemovalRule ownerRemoval,
    IRoleReader reader,
    ActorPermissions actorPermissions,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<ReplaceRoleAssignmentsCommand, IReadOnlyList<RoleAssignmentDto>>
{
    public async Task<Result<IReadOnlyList<RoleAssignmentDto>>> HandleAsync(ReplaceRoleAssignmentsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.SubjectId == Guid.Empty || command.SubjectType is not ("user" or "client") || command.RoleRefs.Any(string.IsNullOrWhiteSpace) || actor.Actor.Id is not { } by)
        {
            return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(Error.Validation("role.assignment_invalid", "Give the roles of one user or client."));
        }

        var wanted = command.RoleRefs.Distinct(StringComparer.Ordinal).ToList();
        if (command.IfMatch is not { } ifMatch)
        {
            return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(Error.Validation("role.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        // Locked before the read: of two saves from one version, the second waits and then sees the first.
        await writer.LockSubjectAsync(RoleEvents.Org(context), command.SubjectType, command.SubjectId, cancellationToken);
        var current = await reader.RolesOfAsync(command.SubjectType, command.SubjectId, cancellationToken);
        if (!ContentVersion.Matches(ifMatch, current))
        {
            return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(Error.PreconditionFailed("role.stale_version", "These roles were changed by someone else; reload and retry."));
        }

        var (roles, held) = await actorPermissions.ResolveAsync(cancellationToken);
        var added = wanted.Except(current, StringComparer.Ordinal).ToList();
        var removed = current.Except(wanted, StringComparer.Ordinal).ToList();

        foreach (var role in added)
        {
            if (role.StartsWith("platform-", StringComparison.Ordinal))
            {
                return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(Error.Validation("role.not_assignable", "Platform roles are assigned through platform administrators."));
            }

            if (role == PermissionCatalogue.UnitAdminRole)
            {
                return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(Error.Validation("role.not_assignable", "The unit administrator role is held in a unit: make the person a unit-admin member of it."));
            }

            if (!roles.Contains(role))
            {
                return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(Error.NotFound("role.not_found", "No such role."));
            }

            var ceiling = GrantCeiling.Check(held, roles.EffectivePermissions([role]), roles.Registered);
            if (ceiling.IsFailure)
            {
                return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(ceiling.Error);
            }
        }

        var organizationId = RoleEvents.Org(context);
        foreach (var role in removed)
        {
            if (role == UnassignRoleHandler.OwnerRole && command.SubjectType != "client"
                && await ownerRemoval.CheckAsync(organizationId, command.SubjectId, cancellationToken) is { IsFailure: true } refused)
            {
                return Result.Failure<IReadOnlyList<RoleAssignmentDto>>(refused.Error);
            }

            await writer.UnassignAsync(organizationId, command.SubjectType, command.SubjectId, role, cancellationToken);
            await RoleEvents.PublishAsync(outbox, AuthorizationEventTypes.RoleUnassigned, new RoleUnassigned(command.SubjectId, role), organizationId, correlation, actor, clock, cancellationToken);
        }

        foreach (var role in added)
        {
            if (await writer.AssignAsync(organizationId, command.SubjectType, command.SubjectId, role, by, cancellationToken))
            {
                await RoleEvents.PublishAsync(outbox, AuthorizationEventTypes.RoleAssigned, new RoleAssigned(command.SubjectId, role), organizationId, correlation, actor, clock, cancellationToken);
            }
        }

        return Result.Success<IReadOnlyList<RoleAssignmentDto>>([.. wanted.Select(r => new RoleAssignmentDto(command.SubjectId, r))]);
    }
}
