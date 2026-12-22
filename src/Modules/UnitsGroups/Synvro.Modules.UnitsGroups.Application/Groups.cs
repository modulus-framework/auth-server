using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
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

/// <summary>Persistence port for groups. Every call runs inside the command's unit of work, with the organization set for row-level security.</summary>
public interface IGroupStore
{
    /// <summary>False when a sibling of the same scope already has the name (ignoring case).</summary>
    Task<bool> AddAsync(Guid organizationId, Group group, CancellationToken cancellationToken);

    Task<StoredGroup?> FindAsync(Guid groupId, bool forUpdate, CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredGroup>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken);

    Task<int> SubtreeHeightAsync(Group group, CancellationToken cancellationToken);

    Task<bool> HasChildrenAsync(Guid groupId, CancellationToken cancellationToken);

    /// <summary>The name. False when a sibling has it.</summary>
    Task<bool> RenameAsync(Group group, CancellationToken cancellationToken);

    /// <summary>The group with its new parent, depth and path, and every group below it moved along. False when a sibling at the new place has the name.</summary>
    Task<bool> MoveAsync(Group before, Group after, CancellationToken cancellationToken);

    /// <summary>Takes the group and its memberships away.</summary>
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
public sealed record CreateGroupCommand(Guid? UnitId, Guid? ParentId, string? Name)
    : ICommand<GroupDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<GroupDto>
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

public sealed class PatchGroupHandler(IGroupStore store) : ICommandHandler<PatchGroupCommand, GroupDto>
{
    public async Task<Result<GroupDto>> HandleAsync(PatchGroupCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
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
        }

        if ((command.Move && !await store.MoveAsync(before, moved, cancellationToken)) || !await store.RenameAsync(moved, cancellationToken))
        {
            return Result.Failure<GroupDto>(GroupErrors.NameTaken);
        }

        return await store.FindAsync(command.GroupId, forUpdate: false, cancellationToken) is { } after ? Result.Success(GroupDto.Of(after)) : Result.Failure<GroupDto>(GroupErrors.NotFound);
    }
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

public sealed class DeleteGroupHandler(IGroupStore store) : ICommandHandler<DeleteGroupCommand, GroupMemberDto>
{
    public async Task<Result<GroupMemberDto>> HandleAsync(DeleteGroupCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.GroupId, forUpdate: true, cancellationToken) is null)
        {
            return Result.Failure<GroupMemberDto>(GroupErrors.NotFound);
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
public sealed record AddGroupMemberCommand(Guid GroupId, Guid UserId)
    : ICommand<GroupMemberDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<GroupMemberDto>
{
    string IPermissionGuarded.Permission => "group.member.manage";

    string IAuditedCommand.AuditAction => "group.member.add";

    AuditDetails IAuditedCommand<GroupMemberDto>.Audit(GroupMemberDto response, OrganizationId? organization) => AuditDetails.On("group", GroupId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("group", GroupId);
}

public sealed class AddGroupMemberHandler(IGroupStore store, IUserDirectory users, IOrganizationContextAccessor context) : ICommandHandler<AddGroupMemberCommand, GroupMemberDto>
{
    public async Task<Result<GroupMemberDto>> HandleAsync(AddGroupMemberCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        // The group is locked: a delete at the same time waits, and a member is never added to a group that is gone.
        if (await store.FindAsync(command.GroupId, forUpdate: true, cancellationToken) is null)
        {
            return Result.Failure<GroupMemberDto>(GroupErrors.NotFound);
        }

        if (!await users.ExistsAsync(organization, command.UserId, cancellationToken))
        {
            return Result.Failure<GroupMemberDto>(UnitErrors.UserNotFound);
        }

        return Result.Success(new GroupMemberDto(command.UserId, await store.AddMemberAsync(organization, command.GroupId, command.UserId, cancellationToken)));
    }
}

/// <summary>FR-ORG-003: take a person out of a group. Succeeds when they were not in it, so a request repeated after a failure finishes the job.</summary>
public sealed record RemoveGroupMemberCommand(Guid GroupId, Guid UserId)
    : ICommand<GroupMemberDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<GroupMemberDto>
{
    string IPermissionGuarded.Permission => "group.member.manage";

    string IAuditedCommand.AuditAction => "group.member.remove";

    AuditDetails IAuditedCommand<GroupMemberDto>.Audit(GroupMemberDto response, OrganizationId? organization) => AuditDetails.On("group", GroupId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("group", GroupId);
}

public sealed class RemoveGroupMemberHandler(IGroupStore store) : ICommandHandler<RemoveGroupMemberCommand, GroupMemberDto>
{
    public async Task<Result<GroupMemberDto>> HandleAsync(RemoveGroupMemberCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.GroupId, forUpdate: false, cancellationToken) is null)
        {
            return Result.Failure<GroupMemberDto>(GroupErrors.NotFound);
        }

        await store.RemoveMemberAsync(command.GroupId, command.UserId, cancellationToken);
        return Result.Success(new GroupMemberDto(command.UserId));
    }
}

/// <summary>Read side of the groups (permission <c>group.read</c>).</summary>
public sealed class GroupQueries(IGroupStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public const int MaxPageSize = 100;

    public async Task<Result<GroupDto>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("group.read", cancellationToken))
        {
            return Result.Failure<GroupDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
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
        if (!await authorizer.IsAllowedAsync("group.read", cancellationToken))
        {
            return Result.Failure<GroupPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (!Cursors.TryRead(cursor, out var after))
        {
            return Result.Failure<GroupPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await store.ListAsync(size + 1, after, cancellationToken);
            var items = rows.Take(size).Select(GroupDto.Of).ToList();
            return Result.Success(new GroupPage(items, rows.Count > size ? Cursors.Write(items[^1].Id) : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<GroupMemberPage>> ListMembersAsync(Guid groupId, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("group.read", cancellationToken))
        {
            return Result.Failure<GroupMemberPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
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
