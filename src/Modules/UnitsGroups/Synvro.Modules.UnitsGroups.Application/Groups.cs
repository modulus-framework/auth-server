using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.UnitsGroups.Domain;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UnitsGroups.Application;

/// <summary>A group as the API shows it (FR-ORG-003).</summary>
public sealed record GroupDto(Guid Id, Guid? UnitId, Guid? ParentId, string Name, int Depth, int RowVersion = 1, DateTimeOffset? CreatedAt = null)
{
    public static GroupDto Of(StoredGroup stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var g = stored.Group;
        return new(g.Id, g.UnitId, g.ParentId, g.Name, g.Depth, stored.RowVersion, stored.CreatedAt);
    }

    public static GroupDto Of(Group g)
    {
        ArgumentNullException.ThrowIfNull(g);
        return new(g.Id, g.UnitId, g.ParentId, g.Name, g.Depth);
    }
}

public sealed record StoredGroup(Group Group, int RowVersion, DateTimeOffset CreatedAt);

public sealed record GroupPage(IReadOnlyList<GroupDto> Items, string? NextCursor);

/// <summary>A member of a group. <see cref="Created"/> is true when this answer is the one that made the membership.</summary>
public sealed record GroupMemberDto(Guid UserId, bool Created = false);

public sealed record GroupMemberPage(IReadOnlyList<GroupMemberDto> Items, string? NextCursor);

/// <summary>The roles a group itself holds (FR-ORG-004), in ordinal order: built-in role names and custom role ids. Its version (<c>ContentVersion</c>) is the ETag.</summary>
public sealed record GroupRolesDto(IReadOnlyList<string> Ids);

/// <summary>Persistence port for groups. Every call runs inside the command's unit of work, with the organization set for row-level security.</summary>
public interface IGroupStore
{
    /// <summary>False when a sibling of the same scope already has the name (ignoring case).</summary>
    Task<bool> AddAsync(Guid organizationId, Group group, CancellationToken cancellationToken);

    Task<StoredGroup?> FindAsync(Guid groupId, bool forUpdate, CancellationToken cancellationToken);

    /// <param name="onlyUnits">When given, only groups in these units are returned.</param>
    Task<IReadOnlyList<StoredGroup>> ListAsync(int limit, Guid? after, IReadOnlyList<Guid>? onlyUnits, CancellationToken cancellationToken);

    Task<int> SubtreeHeightAsync(Group group, CancellationToken cancellationToken);

    Task<bool> HasChildrenAsync(Guid groupId, CancellationToken cancellationToken);

    /// <summary>The name. False when a sibling has it.</summary>
    Task<bool> RenameAsync(Group group, CancellationToken cancellationToken);

    /// <summary>The group with its new parent, depth and path, and every group below it moved along. False when a sibling at the new place has the name.</summary>
    Task<bool> MoveAsync(Group before, Group after, CancellationToken cancellationToken);

    /// <summary>See <c>IUnitStore.LockTreeAsync</c>.</summary>
    Task LockTreeAsync(CancellationToken cancellationToken);

    /// <summary>The roles linked to the group itself.</summary>
    Task<IReadOnlyList<string>> RolesAsync(Guid groupId, CancellationToken cancellationToken);

    /// <summary>The roles its members hold through it: its own and those of every group it is inside.</summary>
    Task<IReadOnlyList<string>> EffectiveRolesAsync(Group group, CancellationToken cancellationToken);

    Task<bool> IsMemberAsync(Guid groupId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The applications the group itself is assigned to, in id order.</summary>
    Task<IReadOnlyList<Guid>> ApplicationsAsync(Guid groupId, CancellationToken cancellationToken);

    Task SetApplicationsAsync(Guid organizationId, Guid groupId, IReadOnlyList<Guid> applicationIds, Guid assignedBy, CancellationToken cancellationToken);

    /// <summary>Makes the roles of the group exactly these.</summary>
    Task SetRolesAsync(Guid organizationId, Guid groupId, IReadOnlyCollection<string> roleRefs, Guid assignedBy, CancellationToken cancellationToken);

    /// <summary>Takes the group, its memberships and its roles away.</summary>
    Task DeleteAsync(Guid groupId, CancellationToken cancellationToken);

    /// <summary>True when the membership is new.</summary>
    Task<bool> AddMemberAsync(Guid organizationId, Guid groupId, Guid userId, CancellationToken cancellationToken);

    Task RemoveMemberAsync(Guid groupId, Guid userId, CancellationToken cancellationToken);

    Task<IReadOnlyList<GroupMemberDto>> ListMembersAsync(Guid groupId, int limit, Guid? after, CancellationToken cancellationToken);
}

internal static class GroupErrors
{
    public static Error NotFound => Error.NotFound("group.not_found", "No such group.");

    public static Error NameTaken => Error.Conflict("group.name_taken", "A group with this name already exists at this place.");

    public static Error Stale => Error.Conflict("group.stale_version", "The group was changed by someone else; reload and retry.");
}

/// <summary>FR-ORG-003: a group, organization-wide or inside a unit, at the top or inside another group (which sets its scope).</summary>
public sealed record CreateGroupCommand(Guid? UnitId, Guid? ParentId, string? Name, string? IdempotencyKey = null)
    : ICommand<GroupDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<GroupDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "group.create";

    string IAuditedCommand.AuditAction => "group.create";

    AuditDetails IAuditedCommand<GroupDto>.Audit(GroupDto response, OrganizationId? organization) => AuditDetails.On("group", response.Id);

    // The group does not exist yet and the parent is text from the request: a refusal names nothing.
    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateGroupHandler(IGroupStore groups, IUnitStore units, IOrganizationContextAccessor context) : ICommandHandler<CreateGroupCommand, GroupDto>
{
    public async Task<Result<GroupDto>> HandleAsync(CreateGroupCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var id = Guid.CreateVersion7();
        await groups.LockTreeAsync(cancellationToken);
        Result<Group> created;
        if (command.ParentId is { } parentId)
        {
            if (await groups.FindAsync(parentId, forUpdate: false, cancellationToken) is not { } parent)
            {
                return Result.Failure<GroupDto>(GroupErrors.NotFound);
            }

            created = Group.CreateChild(id, parent.Group, command.UnitId, command.Name);
        }
        else
        {
            if (command.UnitId is { } unitId && await units.FindAsync(unitId, forUpdate: false, cancellationToken) is null)
            {
                return Result.Failure<GroupDto>(UnitErrors.NotFound);
            }

            created = Group.CreateRoot(id, command.UnitId, command.Name);
        }

        if (created.IsFailure)
        {
            return Result.Failure<GroupDto>(created.Error);
        }

        return await groups.AddAsync(organization, created.Value, cancellationToken) ? Result.Success(GroupDto.Of(created.Value)) : Result.Failure<GroupDto>(GroupErrors.NameTaken);
    }
}

/// <summary>FR-ORG-003, AS-ORG-05: change a group's name and place (a new parent, or the top with <see cref="Move"/> and no parent), all or none, if it is still as read (<see cref="IfMatch"/>).</summary>
public sealed record PatchGroupCommand(Guid GroupId, int? IfMatch, string? Name, bool Move, Guid? NewParentId)
    : ICommand<GroupDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<GroupDto>
{
    public static PatchGroupCommand RenameTo(Guid groupId, string? name) => new(groupId, null, name ?? string.Empty, false, null) { Unchecked = true };

    public static PatchGroupCommand MoveTo(Guid groupId, Guid? newParentId) => new(groupId, null, null, true, newParentId) { Unchecked = true };

    /// <summary>For code that holds no ETag (tests of the rules): the version is not compared. The API never sets it.</summary>
    public bool Unchecked { get; init; }

    string IPermissionGuarded.Permission => "group.update";

    string IAuditedCommand.AuditAction => Name is not null && Move ? "group.update" : Move ? "group.move" : "group.rename";

    AuditDetails IAuditedCommand<GroupDto>.Audit(GroupDto response, OrganizationId? organization) => AuditDetails.On("group", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("group", GroupId);
}

public sealed class PatchGroupHandler(IGroupStore store, IRoleGrantGate gate) : ICommandHandler<PatchGroupCommand, GroupDto>
{
    public async Task<Result<GroupDto>> HandleAsync(PatchGroupCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Move)
        {
            await store.LockTreeAsync(cancellationToken);
        }

        if (await store.FindAsync(command.GroupId, forUpdate: true, cancellationToken) is not { } stored)
        {
            return Result.Failure<GroupDto>(GroupErrors.NotFound);
        }

        if (!command.Unchecked && command.IfMatch is not { })
        {
            return Result.Failure<GroupDto>(Error.Validation("group.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        if (command.Name is null && !command.Move)
        {
            return Result.Failure<GroupDto>(Error.Validation("group.patch_empty", "At least one field to change is required."));
        }

        if (!command.Unchecked && stored.RowVersion != command.IfMatch)
        {
            return Result.Failure<GroupDto>(GroupErrors.Stale);
        }

        var before = stored.Group;
        var group = before;
        if (command.Name is not null)
        {
            var renamed = group.Rename(command.Name);
            if (renamed.IsFailure)
            {
                return Result.Failure<GroupDto>(renamed.Error);
            }

            group = renamed.Value;
        }

        var moved = group;
        if (command.Move)
        {
            var height = await store.SubtreeHeightAsync(before, cancellationToken);
            Result<Group> result;
            if (command.NewParentId is { } parentId)
            {
                if (await store.FindAsync(parentId, forUpdate: false, cancellationToken) is not { } parent)
                {
                    return Result.Failure<GroupDto>(GroupErrors.NotFound);
                }

                result = group.MoveUnder(parent.Group, height);
            }
            else
            {
                result = group.MoveToRoot(height);
            }

            if (result.IsFailure)
            {
                return Result.Failure<GroupDto>(result.Error);
            }

            moved = result.Value;

            // The members of the group, and of the groups inside it, trade the roles of the groups above the old place for those above the new one.
            var was = await InheritedAsync(before.ParentId, cancellationToken);
            var becomes = await InheritedAsync(moved.ParentId, cancellationToken);
            var allowed = await gate.CheckAsync([.. becomes.Except(was)], [.. was.Except(becomes)], cancellationToken);
            if (allowed.IsFailure)
            {
                return Result.Failure<GroupDto>(allowed.Error);
            }
        }

        if ((command.Move && !await store.MoveAsync(before, moved, cancellationToken)) || !await store.RenameAsync(moved, cancellationToken))
        {
            return Result.Failure<GroupDto>(GroupErrors.NameTaken);
        }

        return await store.FindAsync(command.GroupId, forUpdate: false, cancellationToken) is { } after ? Result.Success(GroupDto.Of(after)) : Result.Failure<GroupDto>(GroupErrors.NotFound);
    }

    private async Task<IReadOnlyList<string>> InheritedAsync(Guid? parentId, CancellationToken cancellationToken) =>
        parentId is { } id && await store.FindAsync(id, forUpdate: false, cancellationToken) is { } parent
            ? await store.EffectiveRolesAsync(parent.Group, cancellationToken)
            : [];
}

/// <summary>FR-ORG-003: delete a group and its memberships. Refused while groups are inside it.</summary>
public sealed record DeleteGroupCommand(Guid GroupId)
    : ICommand<GroupMemberDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<GroupMemberDto>
{
    string IPermissionGuarded.Permission => "group.delete";

    string IAuditedCommand.AuditAction => "group.delete";

    AuditDetails IAuditedCommand<GroupMemberDto>.Audit(GroupMemberDto response, OrganizationId? organization) => AuditDetails.On("group", GroupId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("group", GroupId);
}

public sealed class DeleteGroupHandler(IGroupStore store, IRoleGrantGate gate) : ICommandHandler<DeleteGroupCommand, GroupMemberDto>
{
    public async Task<Result<GroupMemberDto>> HandleAsync(DeleteGroupCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        await store.LockTreeAsync(cancellationToken);
        if (await store.FindAsync(command.GroupId, forUpdate: true, cancellationToken) is not { } stored)
        {
            return Result.Failure<GroupMemberDto>(GroupErrors.NotFound);
        }

        var allowed = await gate.CheckAsync([], await store.EffectiveRolesAsync(stored.Group, cancellationToken), cancellationToken);
        if (allowed.IsFailure)
        {
            return Result.Failure<GroupMemberDto>(allowed.Error);
        }

        if (await store.HasChildrenAsync(command.GroupId, cancellationToken))
        {
            return Result.Failure<GroupMemberDto>(Error.Conflict("group.has_children", "The group has groups inside it; move or delete them first."));
        }

        await store.DeleteAsync(command.GroupId, cancellationToken);
        return Result.Success(new GroupMemberDto(Guid.Empty));
    }
}

/// <summary>FR-ORG-003: put a person of the organization into a group (once; asking again changes nothing).</summary>
public sealed record AddGroupMemberCommand(Guid GroupId, Guid UserId, string? IdempotencyKey = null)
    : ICommand<GroupMemberDto>, IOrganizationScopedCommand, IResourceScoped, IAuditedCommand<GroupMemberDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "group.member.manage";

    ResourceScope IResourceScoped.Scope => ResourceScope.Group(GroupId);

    string IAuditedCommand.AuditAction => "group.member.add";

    AuditDetails IAuditedCommand<GroupMemberDto>.Audit(GroupMemberDto response, OrganizationId? organization) => AuditDetails.On("group", GroupId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("group", GroupId);
}

public sealed class AddGroupMemberHandler(IGroupStore store, IUserDirectory users, IOrganizationContextAccessor context, IRoleGrantGate gate, IPermissionAuthorizer authorizer, IUnitStore units) : ICommandHandler<AddGroupMemberCommand, GroupMemberDto>
{
    public async Task<Result<GroupMemberDto>> HandleAsync(AddGroupMemberCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        // The group is locked: a delete at the same time waits, and a member is never added to a group that is gone.
        if (await store.FindAsync(command.GroupId, forUpdate: true, cancellationToken) is not { } stored)
        {
            return Result.Failure<GroupMemberDto>(GroupErrors.NotFound);
        }

        if (!await users.ExistsAsync(organization, command.UserId, cancellationToken))
        {
            return Result.Failure<GroupMemberDto>(UnitErrors.UserNotFound);
        }

        // A unit administrator manages the members of their own unit: they put nobody else in its groups.
        if (!await authorizer.HoldsAsync("group.member.manage", cancellationToken)
            && (stored.Group.UnitId is not { } unit || !await units.IsMemberAsync(unit, command.UserId, cancellationToken)))
        {
            return Result.Failure<GroupMemberDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        // Joining a group with roles is being given them.
        if (!await store.IsMemberAsync(command.GroupId, command.UserId, cancellationToken))
        {
            var allowed = await gate.CheckAsync(await store.EffectiveRolesAsync(stored.Group, cancellationToken), [], cancellationToken);
            if (allowed.IsFailure)
            {
                return Result.Failure<GroupMemberDto>(allowed.Error);
            }
        }

        return Result.Success(new GroupMemberDto(command.UserId, await store.AddMemberAsync(organization, command.GroupId, command.UserId, cancellationToken)));
    }
}

/// <summary>FR-ORG-003: take a person out of a group. Succeeds when they were not in it, so a request repeated after a failure finishes the job.</summary>
public sealed record RemoveGroupMemberCommand(Guid GroupId, Guid UserId)
    : ICommand<GroupMemberDto>, IOrganizationScopedCommand, IResourceScoped, IAuditedCommand<GroupMemberDto>
{
    string IPermissionGuarded.Permission => "group.member.manage";

    ResourceScope IResourceScoped.Scope => ResourceScope.Group(GroupId);

    string IAuditedCommand.AuditAction => "group.member.remove";

    AuditDetails IAuditedCommand<GroupMemberDto>.Audit(GroupMemberDto response, OrganizationId? organization) => AuditDetails.On("group", GroupId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("group", GroupId);
}

public sealed class RemoveGroupMemberHandler(IGroupStore store, IRoleGrantGate gate) : ICommandHandler<RemoveGroupMemberCommand, GroupMemberDto>
{
    public async Task<Result<GroupMemberDto>> HandleAsync(RemoveGroupMemberCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.GroupId, forUpdate: true, cancellationToken) is not { } stored)
        {
            return Result.Failure<GroupMemberDto>(GroupErrors.NotFound);
        }

        if (await store.IsMemberAsync(command.GroupId, command.UserId, cancellationToken))
        {
            var allowed = await gate.CheckAsync([], await store.EffectiveRolesAsync(stored.Group, cancellationToken), cancellationToken);
            if (allowed.IsFailure)
            {
                return Result.Failure<GroupMemberDto>(allowed.Error);
            }
        }

        await store.RemoveMemberAsync(command.GroupId, command.UserId, cancellationToken);
        return Result.Success(new GroupMemberDto(command.UserId));
    }
}

/// <summary>
/// FR-ORG-004: make the roles of a group exactly this set, from the version read (<see cref="IfMatch"/>, the ETag of the roles). Its members, and the members of the groups inside it,
/// hold them from the next decision on (AS-ORG-06). The same rules as for a direct assignment: <c>role.assign</c>, step-up, grant ceiling; ownership is never given to a group.
/// </summary>
public sealed record PutGroupRolesCommand(Guid GroupId, IReadOnlyList<string> RoleRefs, string? IfMatch)
    : ICommand<GroupRolesDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<GroupRolesDto>
{
    public const int MaxRoles = 50;

    string IPermissionGuarded.Permission => "role.assign";

    string IAuditedCommand.AuditAction => "group.roles.replace";

    AuditDetails IAuditedCommand<GroupRolesDto>.Audit(GroupRolesDto response, OrganizationId? organization) => AuditDetails.On("group", GroupId, [.. response.Ids]);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("group", GroupId);
}

public sealed class PutGroupRolesHandler(IGroupStore store, IRoleGrantGate gate, ICurrentActor actor, IOrganizationContextAccessor context) : ICommandHandler<PutGroupRolesCommand, GroupRolesDto>
{
    public async Task<Result<GroupRolesDto>> HandleAsync(PutGroupRolesCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (command.RoleRefs.Count > PutGroupRolesCommand.MaxRoles || command.RoleRefs.Any(string.IsNullOrWhiteSpace) || actor.Actor.Id is not { } by)
        {
            return Result.Failure<GroupRolesDto>(Error.Validation("group.roles_invalid", $"Give at most {PutGroupRolesCommand.MaxRoles} roles."));
        }

        if (command.IfMatch is not { } ifMatch)
        {
            return Result.Failure<GroupRolesDto>(Error.Validation("group.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        // Locked before the read: of two saves from one version the second waits and then sees the first, and a member added meanwhile waits for these roles.
        if (await store.FindAsync(command.GroupId, forUpdate: true, cancellationToken) is null)
        {
            return Result.Failure<GroupRolesDto>(GroupErrors.NotFound);
        }

        var current = await store.RolesAsync(command.GroupId, cancellationToken);
        if (!ContentVersion.Matches(ifMatch, current))
        {
            return Result.Failure<GroupRolesDto>(Error.PreconditionFailed("group.roles_stale", "The roles of this group were changed by someone else; reload and retry."));
        }

        var wanted = command.RoleRefs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var allowed = await gate.CheckAsync([.. wanted.Except(current)], [.. current.Except(wanted)], cancellationToken);
        if (allowed.IsFailure)
        {
            return Result.Failure<GroupRolesDto>(allowed.Error);
        }

        await store.SetRolesAsync(organization, command.GroupId, wanted, by, cancellationToken);
        return Result.Success(new GroupRolesDto(wanted));
    }
}

/// <summary>The applications a group is assigned to; <see cref="ETag"/> is what <c>If-Match</c> compares.</summary>
public sealed record GroupApplicationsDto(IReadOnlyList<Guid> Ids)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string ETag => ContentVersion.Of([.. Ids.Select(i => i.ToString())]);
}

/// <summary>
/// FR-ORG-004, AS-APP-08: make the applications of a group exactly this set. Its members, and the members of the groups inside it, may sign in to those that require an assignment, from
/// the next request on. <see cref="IfMatch"/> is compared when given.
/// </summary>
public sealed record PutGroupApplicationsCommand(Guid GroupId, IReadOnlyList<Guid> ApplicationIds, string? IfMatch)
    : ICommand<GroupApplicationsDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<GroupApplicationsDto>
{
    public const int MaxApplications = 100;

    string IPermissionGuarded.Permission => "app.assign";

    string IAuditedCommand.AuditAction => "group.applications.replace";

    AuditDetails IAuditedCommand<GroupApplicationsDto>.Audit(GroupApplicationsDto response, OrganizationId? organization) => AuditDetails.On("group", GroupId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("group", GroupId);
}

public sealed class PutGroupApplicationsHandler(IGroupStore store, IApplicationCatalog applications, ICurrentActor actor, IOrganizationContextAccessor context) : ICommandHandler<PutGroupApplicationsCommand, GroupApplicationsDto>
{
    public async Task<Result<GroupApplicationsDto>> HandleAsync(PutGroupApplicationsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var wanted = command.ApplicationIds.Distinct().Order().ToList();
        if (wanted.Count > PutGroupApplicationsCommand.MaxApplications || actor.Actor.Id is not { } by)
        {
            return Result.Failure<GroupApplicationsDto>(Error.Validation("group.applications_invalid", $"Give at most {PutGroupApplicationsCommand.MaxApplications} applications."));
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (await store.FindAsync(command.GroupId, forUpdate: true, cancellationToken) is null)
        {
            return Result.Failure<GroupApplicationsDto>(GroupErrors.NotFound);
        }

        var current = await store.ApplicationsAsync(command.GroupId, cancellationToken);
        if (command.IfMatch is { } ifMatch && !ContentVersion.Matches(ifMatch, [.. current.Select(i => i.ToString())]))
        {
            return Result.Failure<GroupApplicationsDto>(Error.PreconditionFailed("group.applications_stale", "The applications of this group were changed by someone else; reload and retry."));
        }

        foreach (var id in wanted.Except(current))
        {
            if (!await applications.ExistsAsync(id, cancellationToken))
            {
                return Result.Failure<GroupApplicationsDto>(Error.NotFound("application.not_found", "No such application."));
            }
        }

        await store.SetApplicationsAsync(organization, command.GroupId, wanted, by, cancellationToken);
        return Result.Success(new GroupApplicationsDto(await store.ApplicationsAsync(command.GroupId, cancellationToken)));
    }
}

/// <summary>Read side of the groups (permission <c>group.read</c>).</summary>
public sealed class GroupQueries(IGroupStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public const int MaxPageSize = 100;

    public async Task<Result<GroupDto>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await Reads.RefusalAsync(authorizer, "group.read", ResourceScope.Group(id), GroupErrors.NotFound, cancellationToken) is { } refused)
        {
            return Result.Failure<GroupDto>(refused);
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(id, forUpdate: false, cancellationToken) is { } stored ? Result.Success(GroupDto.Of(stored)) : Result.Failure<GroupDto>(GroupErrors.NotFound);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<GroupPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        var (only, refused) = await Reads.ListScopeAsync(authorizer, "group.read", cancellationToken);
        if (refused is not null)
        {
            return Result.Failure<GroupPage>(refused);
        }

        if (!Cursors.TryRead(cursor, out var after))
        {
            return Result.Failure<GroupPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await store.ListAsync(size + 1, after, only, cancellationToken);
            var items = rows.Take(size).Select(GroupDto.Of).ToList();
            return Result.Success(new GroupPage(items, rows.Count > size ? Cursors.Write(items[^1].Id) : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    /// <summary>The roles the group itself holds (permission <c>role.read</c>).</summary>
    public async Task<Result<GroupRolesDto>> GetRolesAsync(Guid groupId, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("role.read", cancellationToken))
        {
            return Result.Failure<GroupRolesDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(groupId, forUpdate: false, cancellationToken) is null
                ? Result.Failure<GroupRolesDto>(GroupErrors.NotFound)
                : Result.Success(new GroupRolesDto(await store.RolesAsync(groupId, cancellationToken)));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    /// <summary>The applications the group itself is assigned to (permission <c>app.read</c>).</summary>
    public async Task<Result<GroupApplicationsDto>> GetApplicationsAsync(Guid groupId, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("app.read", cancellationToken))
        {
            return Result.Failure<GroupApplicationsDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(groupId, forUpdate: false, cancellationToken) is null
                ? Result.Failure<GroupApplicationsDto>(GroupErrors.NotFound)
                : Result.Success(new GroupApplicationsDto(await store.ApplicationsAsync(groupId, cancellationToken)));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<GroupMemberPage>> ListMembersAsync(Guid groupId, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (await Reads.RefusalAsync(authorizer, "group.read", ResourceScope.Group(groupId), GroupErrors.NotFound, cancellationToken) is { } refused)
        {
            return Result.Failure<GroupMemberPage>(refused);
        }

        if (!Cursors.TryRead(cursor, out var after))
        {
            return Result.Failure<GroupMemberPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            if (await store.FindAsync(groupId, forUpdate: false, cancellationToken) is null)
            {
                return Result.Failure<GroupMemberPage>(GroupErrors.NotFound);
            }

            var rows = await store.ListMembersAsync(groupId, size + 1, after, cancellationToken);
            var items = rows.Take(size).ToList();
            return Result.Success(new GroupMemberPage(items, rows.Count > size ? Cursors.Write(items[^1].UserId) : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}

/// <summary>Opaque cursors over ids (time-ordered, so id order is creation order).</summary>
internal static class Cursors
{
    public static string Write(Guid id) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(id.ToString("N"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>An absent cursor is fine (the first page); a malformed one is not.</summary>
    public static bool TryRead(string? cursor, out Guid? id)
    {
        id = null;
        if (string.IsNullOrEmpty(cursor))
        {
            return true;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
            if (!Guid.TryParseExact(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded)), "N", out var parsed))
            {
                return false;
            }

            id = parsed;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
