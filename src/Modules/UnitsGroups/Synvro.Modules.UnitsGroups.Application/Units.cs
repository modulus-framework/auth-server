using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.UnitsGroups.Domain;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UnitsGroups.Application;

/// <summary>A unit as the API shows it (FR-ORG-001).</summary>
public sealed record UnitDto(Guid Id, Guid? ParentId, string Name, string Status, int Depth, int RowVersion = 1, DateTimeOffset? CreatedAt = null)
{
    public static UnitDto Of(Unit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return new(unit.Id, unit.ParentId, unit.Name, unit.Status.ToString(), unit.Depth);
    }

    public static UnitDto Of(StoredUnit stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return Of(stored.Unit) with { RowVersion = stored.RowVersion, CreatedAt = stored.CreatedAt };
    }
}

/// <summary>A unit with what the store keeps beside it: the version for <c>If-Match</c> and the creation time.</summary>
public sealed record StoredUnit(Unit Unit, int RowVersion, DateTimeOffset CreatedAt);

/// <summary>A member of a unit. <see cref="Created"/> is true when this answer is the one that made the membership.</summary>
public sealed record UnitMemberDto(Guid UserId, string Role, bool Created = false);

public sealed record UnitMemberPage(IReadOnlyList<UnitMemberDto> Items, string? NextCursor);

public sealed record UnitPage(IReadOnlyList<UnitDto> Items, string? NextCursor);

/// <summary>Persistence port. Every call runs inside the command's unit of work, with the organization set for row-level security.</summary>
public interface IUnitStore
{
    /// <summary>False when a sibling already has the name (ignoring case).</summary>
    Task<bool> AddAsync(Guid organizationId, Unit unit, CancellationToken cancellationToken);

    /// <param name="forUpdate">Locks the row until the unit of work ends, for a change that checks the version it read.</param>
    Task<StoredUnit?> FindAsync(Guid unitId, bool forUpdate, CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="limit"/> units after <paramref name="after"/>, in id order (ids are time-ordered).</summary>
    /// <param name="only">When given, no unit outside these is returned.</param>
    Task<IReadOnlyList<StoredUnit>> ListAsync(int limit, Guid? after, IReadOnlyList<Guid>? only, CancellationToken cancellationToken);

    /// <summary>Makes the person a member with the role, or sets the role of a member. True when the membership is new.</summary>
    Task<bool> UpsertMemberAsync(Guid organizationId, Guid unitId, Guid userId, string role, CancellationToken cancellationToken);

    Task RemoveMemberAsync(Guid unitId, Guid userId, CancellationToken cancellationToken);

    Task<bool> HasChildrenAsync(Guid unitId, CancellationToken cancellationToken);

    /// <summary>True when a group is in the unit (groups keep their unit by id, so the unit is not deleted from under them).</summary>
    Task<bool> HasGroupsAsync(Guid unitId, CancellationToken cancellationToken);

    Task<int> CountMembersAsync(Guid unitId, CancellationToken cancellationToken);

    Task<bool> IsMemberAsync(Guid unitId, Guid userId, CancellationToken cancellationToken);

    Task<bool> HasAdminsAsync(Guid unitId, CancellationToken cancellationToken);

    Task<bool> IsAdminAsync(Guid unitId, Guid userId, CancellationToken cancellationToken);

    Task<bool> GetMfaRequiredAsync(Guid unitId, CancellationToken cancellationToken);

    Task SetPolicyAsync(Guid unitId, bool mfaRequired, CancellationToken cancellationToken);

    /// <summary>Moves every member of one unit to another and ends their membership of the first. Where a person is in both, the higher role stays. Returns how many were in the first.</summary>
    Task<int> MoveMembersAsync(Guid organizationId, Guid fromUnitId, Guid toUnitId, CancellationToken cancellationToken);

    Task DeleteAsync(Guid unitId, CancellationToken cancellationToken);

    Task<IReadOnlyList<UnitMemberDto>> ListMembersAsync(Guid unitId, int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>The levels of the subtree of a unit: 1 when nothing is below it.</summary>
    Task<int> SubtreeHeightAsync(Unit unit, CancellationToken cancellationToken);

    /// <summary>Name and status of the unit. False when a sibling already has the name (ignoring case).</summary>
    Task<bool> UpdateAsync(Unit unit, CancellationToken cancellationToken);

    /// <summary>The unit with the new parent, depth and path, and every unit below it moved along. False when a sibling at the new place has the name.</summary>
    Task<bool> MoveAsync(Unit before, Unit after, CancellationToken cancellationToken);

    /// <summary>
    /// Holds every other change of the shape of this organization's unit tree until the unit of work ends. Taken before any row is read for such a change: a parent read by one change
    /// is otherwise moved or deleted by another, and two moves at once can put each unit under the other.
    /// </summary>
    Task LockTreeAsync(CancellationToken cancellationToken);
}

internal static class UnitErrors
{
    public static Error NotFound => Error.NotFound("unit.not_found", "No such unit.");

    public static Error UserNotFound => Error.NotFound("user.not_found", "No such user.");

    public static Error Stale => Error.Conflict("unit.stale_version", "The unit was changed by someone else; reload and retry.");

    public static Error NameTaken => Error.Conflict("unit.name_taken", "A unit with this name already exists at this place.");
}

/// <summary>FR-ORG-001, AS-ORG-01: a unit under a parent, or a root (no parent). At most 5 levels deep.</summary>
public sealed record CreateUnitCommand(Guid? ParentId, string? Name, string? IdempotencyKey = null)
    : ICommand<UnitDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UnitDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "unit.create";

    string IAuditedCommand.AuditAction => "unit.create";

    AuditDetails IAuditedCommand<UnitDto>.Audit(UnitDto response, OrganizationId? organization) => AuditDetails.On("unit", response.Id);

    // The unit does not exist yet, and the parent is text from the request: a refusal names nothing.
    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateUnitHandler(IUnitStore store, IOrganizationContextAccessor context) : ICommandHandler<CreateUnitCommand, UnitDto>
{
    public async Task<Result<UnitDto>> HandleAsync(CreateUnitCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var id = Guid.CreateVersion7();
        await store.LockTreeAsync(cancellationToken);
        Result<Unit> created;
        if (command.ParentId is { } parentId)
        {
            if (await store.FindAsync(parentId, forUpdate: false, cancellationToken) is not { } parent)
            {
                return Result.Failure<UnitDto>(UnitErrors.NotFound);
            }

            created = Unit.CreateChild(id, parent.Unit, command.Name);
        }
        else
        {
            created = Unit.CreateRoot(id, command.Name);
        }

        if (created.IsFailure)
        {
            return Result.Failure<UnitDto>(created.Error);
        }

        return await store.AddAsync(organization, created.Value, cancellationToken) ? Result.Success(UnitDto.Of(created.Value)) : Result.Failure<UnitDto>(UnitErrors.NameTaken);
    }
}

/// <summary>
/// FR-ORG-001, AS-ORG-01: change a unit: its name, its place (a new parent, or the top with <see cref="MoveToTop"/>) and whether it is disabled, all or none, if the unit is still as read
/// (<see cref="IfMatch"/>, the version of the ETag). Everything below a moved unit moves with it.
/// </summary>
public sealed record PatchUnitCommand(Guid UnitId, int? IfMatch, string? Name, bool Move, Guid? NewParentId, bool? Disabled)
    : ICommand<UnitDto>, IOrganizationScopedCommand, IResourceScoped, IAuditedCommand<UnitDto>
{
    public static PatchUnitCommand RenameTo(Guid unitId, string? name) => new(unitId, null, name ?? string.Empty, false, null, null) { Unchecked = true };

    public static PatchUnitCommand MoveTo(Guid unitId, Guid? newParentId) => new(unitId, null, null, true, newParentId, null) { Unchecked = true };

    public static PatchUnitCommand SetDisabled(Guid unitId, bool disabled) => new(unitId, null, null, false, null, disabled) { Unchecked = true };

    /// <summary>For code that holds no ETag (tests of the rules): the version is not compared. The API never sets it.</summary>
    public bool Unchecked { get; init; }

    private int Changes => (Name is null ? 0 : 1) + (Move ? 1 : 0) + (Disabled is null ? 0 : 1);

    string IPermissionGuarded.Permission => "unit.update";

    ResourceScope IResourceScoped.Scope => ResourceScope.Unit(UnitId);

    string IAuditedCommand.AuditAction => Changes != 1 ? "unit.update" : Name is not null ? "unit.rename" : Move ? "unit.move" : Disabled == true ? "unit.disable" : "unit.enable";

    AuditDetails IAuditedCommand<UnitDto>.Audit(UnitDto response, OrganizationId? organization) => AuditDetails.On("unit", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);

    internal bool Empty => Changes == 0;
}

public sealed class PatchUnitHandler(IUnitStore store, IPermissionAuthorizer authorizer) : ICommandHandler<PatchUnitCommand, UnitDto>
{
    public async Task<Result<UnitDto>> HandleAsync(PatchUnitCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        // A unit administrator may rename their unit; where it stands in the tree and whether it is in use is decided for the organization.
        if ((command.Move || command.Disabled is not null) && !await authorizer.HoldsAsync("unit.update", cancellationToken))
        {
            return Result.Failure<UnitDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (command.Move)
        {
            await store.LockTreeAsync(cancellationToken);
        }

        if (await store.FindAsync(command.UnitId, forUpdate: true, cancellationToken) is not { } stored)
        {
            return Result.Failure<UnitDto>(UnitErrors.NotFound);
        }

        if (!command.Unchecked && command.IfMatch is not { })
        {
            return Result.Failure<UnitDto>(Error.Validation("unit.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        if (command.Empty)
        {
            return Result.Failure<UnitDto>(Error.Validation("unit.patch_empty", "At least one field to change is required."));
        }

        if (!command.Unchecked && stored.RowVersion != command.IfMatch)
        {
            return Result.Failure<UnitDto>(UnitErrors.Stale);
        }

        var before = stored.Unit;
        var unit = before;
        if (command.Name is not null)
        {
            var renamed = unit.Rename(command.Name);
            if (renamed.IsFailure)
            {
                return Result.Failure<UnitDto>(renamed.Error);
            }

            unit = renamed.Value;
        }

        if (command.Disabled is { } disabled)
        {
            unit = disabled ? unit.Disable() : unit.Enable();
        }

        var moved = unit;
        if (command.Move)
        {
            var height = await store.SubtreeHeightAsync(before, cancellationToken);
            Result<Unit> result;
            if (command.NewParentId is { } parentId)
            {
                if (await store.FindAsync(parentId, forUpdate: false, cancellationToken) is not { } parent)
                {
                    return Result.Failure<UnitDto>(UnitErrors.NotFound);
                }

                result = unit.MoveUnder(parent.Unit, height);
            }
            else
            {
                result = unit.MoveToRoot(height);
            }

            if (result.IsFailure)
            {
                return Result.Failure<UnitDto>(result.Error);
            }

            moved = result.Value;
        }

        // The place first (it takes everything below along), then the unit's own fields: the second write is the one that counts a new version.
        if ((command.Move && !await store.MoveAsync(before, moved, cancellationToken)) || !await store.UpdateAsync(moved, cancellationToken))
        {
            return Result.Failure<UnitDto>(UnitErrors.NameTaken);
        }

        return await store.FindAsync(command.UnitId, forUpdate: false, cancellationToken) is { } after ? Result.Success(UnitDto.Of(after)) : Result.Failure<UnitDto>(UnitErrors.NotFound);
    }
}

/// <summary>FR-ORG-002: add a person of the organization to a unit with a role, or change the role of a member (one membership per person and unit). Not into a disabled unit.</summary>
public sealed record AddUnitMemberCommand(Guid UnitId, Guid UserId, string? Role, string? IdempotencyKey = null)
    : ICommand<UnitMemberDto>, IOrganizationScopedCommand, IResourceScoped, IAuditedCommand<UnitMemberDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "unit.member.manage";

    ResourceScope IResourceScoped.Scope => ResourceScope.Unit(UnitId);

    string IAuditedCommand.AuditAction => "unit.member.add";

    AuditDetails IAuditedCommand<UnitMemberDto>.Audit(UnitMemberDto response, OrganizationId? organization) => AuditDetails.On("unit", UnitId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class AddUnitMemberHandler(IUnitStore store, IUserDirectory users, IOrganizationContextAccessor context, IRoleGrantGate gate) : ICommandHandler<AddUnitMemberCommand, UnitMemberDto>
{
    public async Task<Result<UnitMemberDto>> HandleAsync(AddUnitMemberCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (await store.FindAsync(command.UnitId, forUpdate: true, cancellationToken) is not { } unit)
        {
            return Result.Failure<UnitMemberDto>(UnitErrors.NotFound);
        }

        if (!UnitRoles.IsValid(command.Role))
        {
            return Result.Failure<UnitMemberDto>(Error.Validation("unit.member_role_invalid", "The role must be 'member' or 'unit-admin'."));
        }

        if (unit.Unit.Status == UnitStatus.Disabled)
        {
            return Result.Failure<UnitMemberDto>(Error.Conflict("unit.disabled", "A member cannot be added to a disabled unit."));
        }

        if (!await users.ExistsAsync(organization, command.UserId, cancellationToken))
        {
            return Result.Failure<UnitMemberDto>(UnitErrors.UserNotFound);
        }

        if (command.Role == UnitRoles.UnitAdmin)
        {
            var allowed = await gate.CheckUnitAdminAsync(command.UnitId, cancellationToken);
            if (allowed.IsFailure)
            {
                return Result.Failure<UnitMemberDto>(allowed.Error);
            }
        }

        var created = await store.UpsertMemberAsync(organization, command.UnitId, command.UserId, command.Role!, cancellationToken);
        return Result.Success(new UnitMemberDto(command.UserId, command.Role!, created));
    }
}

/// <summary>FR-ORG-002: take a person out of a unit. Succeeds when they were not a member, so a request repeated after a failure finishes the job.</summary>
public sealed record RemoveUnitMemberCommand(Guid UnitId, Guid UserId)
    : ICommand<UnitMemberDto>, IOrganizationScopedCommand, IResourceScoped, IAuditedCommand<UnitMemberDto>
{
    string IPermissionGuarded.Permission => "unit.member.manage";

    ResourceScope IResourceScoped.Scope => ResourceScope.Unit(UnitId);

    string IAuditedCommand.AuditAction => "unit.member.remove";

    AuditDetails IAuditedCommand<UnitMemberDto>.Audit(UnitMemberDto response, OrganizationId? organization) => AuditDetails.On("unit", UnitId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class RemoveUnitMemberHandler(IUnitStore store) : ICommandHandler<RemoveUnitMemberCommand, UnitMemberDto>
{
    public async Task<Result<UnitMemberDto>> HandleAsync(RemoveUnitMemberCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.UnitId, forUpdate: false, cancellationToken) is null)
        {
            return Result.Failure<UnitMemberDto>(UnitErrors.NotFound);
        }

        await store.RemoveMemberAsync(command.UnitId, command.UserId, cancellationToken);
        return Result.Success(new UnitMemberDto(command.UserId, string.Empty));
    }
}

/// <summary>
/// FR-ORG-001, AS-ORG-08: delete a unit. A unit with units below it is refused (move or delete them first). Its members need a decision: <c>block</c> (the default) refuses while there
/// are any, <c>reassign</c> moves them to <see cref="ReassignTo"/>, an enabled unit of the organization. The members and the unit go in one transaction, or none.
/// </summary>
public sealed record DeleteUnitCommand(Guid UnitId, string? Strategy, Guid? ReassignTo)
    : ICommand<UnitMemberDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UnitMemberDto>
{
    public const string Block = "block";

    public const string Reassign = "reassign";

    string IPermissionGuarded.Permission => "unit.delete";

    string IAuditedCommand.AuditAction => "unit.delete";

    AuditDetails IAuditedCommand<UnitMemberDto>.Audit(UnitMemberDto response, OrganizationId? organization) => AuditDetails.On("unit", UnitId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class DeleteUnitHandler(IUnitStore store, IOrganizationContextAccessor context, IRoleGrantGate gate) : ICommandHandler<DeleteUnitCommand, UnitMemberDto>
{
    public async Task<Result<UnitMemberDto>> HandleAsync(DeleteUnitCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        await store.LockTreeAsync(cancellationToken);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var strategy = string.IsNullOrEmpty(command.Strategy) ? DeleteUnitCommand.Block : command.Strategy;
        // The unit is locked: a member added at the same time waits and then finds the unit gone.
        if (await store.FindAsync(command.UnitId, forUpdate: true, cancellationToken) is null)
        {
            return Result.Failure<UnitMemberDto>(UnitErrors.NotFound);
        }

        if (strategy is not (DeleteUnitCommand.Block or DeleteUnitCommand.Reassign) || (strategy == DeleteUnitCommand.Reassign && (command.ReassignTo is null || command.ReassignTo == command.UnitId)))
        {
            return Result.Failure<UnitMemberDto>(Error.Validation("unit.delete_strategy_invalid", "The strategy is 'block' or 'reassign'; 'reassign' needs reassignTo, another unit."));
        }

        if (await store.HasChildrenAsync(command.UnitId, cancellationToken))
        {
            return Result.Failure<UnitMemberDto>(Error.Conflict("unit.has_children", "The unit has units below it; move or delete them first."));
        }

        if (await store.HasGroupsAsync(command.UnitId, cancellationToken))
        {
            return Result.Failure<UnitMemberDto>(Error.Conflict("unit.has_groups", "The unit has groups in it; delete or move them first."));
        }

        var members = await store.CountMembersAsync(command.UnitId, cancellationToken);
        if (members > 0 && strategy == DeleteUnitCommand.Block)
        {
            return Result.Failure<UnitMemberDto>(Error.Conflict("unit.has_members", "The unit has members; delete it with the 'reassign' strategy to move them to another unit."));
        }

        if (strategy == DeleteUnitCommand.Reassign)
        {
            if (await store.FindAsync(command.ReassignTo!.Value, forUpdate: true, cancellationToken) is not { } target)
            {
                return Result.Failure<UnitMemberDto>(UnitErrors.NotFound);
            }

            if (target.Unit.Status == UnitStatus.Disabled)
            {
                return Result.Failure<UnitMemberDto>(Error.Conflict("unit.disabled", "Members cannot be moved to a disabled unit."));
            }

            // Moving the unit's administrators gives them the other unit.
            if (await store.HasAdminsAsync(command.UnitId, cancellationToken))
            {
                var allowed = await gate.CheckUnitAdminAsync(target.Unit.Id, cancellationToken);
                if (allowed.IsFailure)
                {
                    return Result.Failure<UnitMemberDto>(allowed.Error);
                }
            }

            await store.MoveMembersAsync(organization, command.UnitId, target.Unit.Id, cancellationToken);
        }

        await store.DeleteAsync(command.UnitId, cancellationToken);
        return Result.Success(new UnitMemberDto(Guid.Empty, string.Empty));
    }
}

/// <summary>Read side of module 005 (permission <c>unit.read</c>).</summary>
public sealed class UnitQueries(IUnitStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public const int MaxPageSize = 200;

    public async Task<Result<UnitDto>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await Reads.RefusalAsync(authorizer, "unit.read", ResourceScope.Unit(id), UnitErrors.NotFound, cancellationToken) is { } refused)
        {
            return Result.Failure<UnitDto>(refused);
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(id, forUpdate: false, cancellationToken) is { } stored ? Result.Success(UnitDto.Of(stored)) : Result.Failure<UnitDto>(UnitErrors.NotFound);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    /// <summary>The unit's own policy (FR-ORG-005), read by whoever may read the unit.</summary>
    public async Task<Result<UnitPolicyDto>> GetPolicyAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await Reads.RefusalAsync(authorizer, "unit.read", ResourceScope.Unit(id), UnitErrors.NotFound, cancellationToken) is { } refused)
        {
            return Result.Failure<UnitPolicyDto>(refused);
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(id, forUpdate: false, cancellationToken) is null
                ? Result.Failure<UnitPolicyDto>(UnitErrors.NotFound)
                : Result.Success(new UnitPolicyDto(await store.GetMfaRequiredAsync(id, cancellationToken)));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<UnitPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        var (only, refused) = await Reads.ListScopeAsync(authorizer, "unit.read", cancellationToken);
        if (refused is not null)
        {
            return Result.Failure<UnitPage>(refused);
        }

        Guid? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryDecode(cursor, out var decoded))
            {
                return Result.Failure<UnitPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
            }

            after = decoded;
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await store.ListAsync(size + 1, after, only, cancellationToken);
            var items = rows.Take(size).Select(UnitDto.Of).ToList();
            return Result.Success(new UnitPage(items, rows.Count > size ? Encode(items[^1].Id) : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<UnitMemberPage>> ListMembersAsync(Guid unitId, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (await Reads.RefusalAsync(authorizer, "unit.read", ResourceScope.Unit(unitId), UnitErrors.NotFound, cancellationToken) is { } refused)
        {
            return Result.Failure<UnitMemberPage>(refused);
        }

        Guid? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryDecode(cursor, out var decoded))
            {
                return Result.Failure<UnitMemberPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
            }

            after = decoded;
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            if (await store.FindAsync(unitId, forUpdate: false, cancellationToken) is null)
            {
                return Result.Failure<UnitMemberPage>(UnitErrors.NotFound);
            }

            var rows = await store.ListMembersAsync(unitId, size + 1, after, cancellationToken);
            var items = rows.Take(size).ToList();
            return Result.Success(new UnitMemberPage(items, rows.Count > size ? Encode(items[^1].UserId) : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static string Encode(Guid id) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(id.ToString("N"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecode(string cursor, out Guid id)
    {
        id = default;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
            return Guid.TryParseExact(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded)), "N", out id);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>Who may read, for permissions a unit administrator holds in their own unit.</summary>
internal static class Reads
{
    private static Error Denied => Error.Forbidden("authz.denied", "You are not allowed to perform this action.");

    /// <summary>Null when allowed. An administrator of another unit is told there is no such thing (AS-ORG-02), anyone else that they may not.</summary>
    public static async Task<Error?> RefusalAsync(IPermissionAuthorizer authorizer, string permission, ResourceScope scope, Error notFound, CancellationToken cancellationToken) =>
        await authorizer.IsAllowedAsync(permission, scope, cancellationToken) ? null
        : (await authorizer.UnitsWhereAllowedAsync(permission, cancellationToken)).Count > 0 ? notFound
        : Denied;

    /// <summary>What a list is limited to: nothing for the whole organization, the administered units for a unit administrator, a refusal otherwise.</summary>
    public static async Task<(IReadOnlyList<Guid>? Only, Error? Refused)> ListScopeAsync(IPermissionAuthorizer authorizer, string permission, CancellationToken cancellationToken)
    {
        if (await authorizer.HoldsAsync(permission, cancellationToken))
        {
            return (null, null);
        }

        var units = await authorizer.UnitsWhereAllowedAsync(permission, cancellationToken);
        return units.Count > 0 ? (units, null) : await authorizer.IsAllowedAsync(permission, cancellationToken) ? (null, null) : (null, Denied);
    }
}
