using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.UnitsGroups.Domain;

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

public sealed record UnitPage(IReadOnlyList<UnitDto> Items, string? NextCursor);

/// <summary>Persistence port. Every call runs inside the command's unit of work, with the organization set for row-level security.</summary>
public interface IUnitStore
{
    /// <summary>False when a sibling already has the name (ignoring case).</summary>
    Task<bool> AddAsync(Guid organizationId, Unit unit, CancellationToken cancellationToken);

    /// <param name="forUpdate">Locks the row until the unit of work ends, for a change that checks the version it read.</param>
    Task<StoredUnit?> FindAsync(Guid unitId, bool forUpdate, CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="limit"/> units after <paramref name="after"/>, in id order (ids are time-ordered).</summary>
    Task<IReadOnlyList<StoredUnit>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>The levels of the subtree of a unit: 1 when nothing is below it.</summary>
    Task<int> SubtreeHeightAsync(Unit unit, CancellationToken cancellationToken);

    /// <summary>Name and status of the unit. False when a sibling already has the name (ignoring case).</summary>
    Task<bool> UpdateAsync(Unit unit, CancellationToken cancellationToken);

    /// <summary>The unit with the new parent, depth and path, and every unit below it moved along. False when a sibling at the new place has the name.</summary>
    Task<bool> MoveAsync(Unit before, Unit after, CancellationToken cancellationToken);
}

internal static class UnitErrors
{
    public static Error NotFound => Error.NotFound("unit.not_found", "No such unit.");

    public static Error Stale => Error.Conflict("unit.stale_version", "The unit was changed by someone else; reload and retry.");

    public static Error NameTaken => Error.Conflict("unit.name_taken", "A unit with this name already exists at this place.");
}

/// <summary>FR-ORG-001, AS-ORG-01: a unit under a parent, or a root (no parent). At most 5 levels deep.</summary>
public sealed record CreateUnitCommand(Guid? ParentId, string? Name)
    : ICommand<UnitDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UnitDto>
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
    : ICommand<UnitDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UnitDto>
{
    public static PatchUnitCommand RenameTo(Guid unitId, string? name) => new(unitId, null, name ?? string.Empty, false, null, null) { Unchecked = true };

    public static PatchUnitCommand MoveTo(Guid unitId, Guid? newParentId) => new(unitId, null, null, true, newParentId, null) { Unchecked = true };

    public static PatchUnitCommand SetDisabled(Guid unitId, bool disabled) => new(unitId, null, null, false, null, disabled) { Unchecked = true };

    /// <summary>For code that holds no ETag (tests of the rules): the version is not compared. The API never sets it.</summary>
    public bool Unchecked { get; init; }

    private int Changes => (Name is null ? 0 : 1) + (Move ? 1 : 0) + (Disabled is null ? 0 : 1);

    string IPermissionGuarded.Permission => "unit.update";

    string IAuditedCommand.AuditAction => Changes != 1 ? "unit.update" : Name is not null ? "unit.rename" : Move ? "unit.move" : Disabled == true ? "unit.disable" : "unit.enable";

    AuditDetails IAuditedCommand<UnitDto>.Audit(UnitDto response, OrganizationId? organization) => AuditDetails.On("unit", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);

    internal bool Empty => Changes == 0;
}

public sealed class PatchUnitHandler(IUnitStore store) : ICommandHandler<PatchUnitCommand, UnitDto>
{
    public async Task<Result<UnitDto>> HandleAsync(PatchUnitCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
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

/// <summary>Read side of module 005 (permission <c>unit.read</c>).</summary>
public sealed class UnitQueries(IUnitStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public const int MaxPageSize = 100;

    public async Task<Result<UnitDto>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("unit.read", cancellationToken))
        {
            return Result.Failure<UnitDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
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

    public async Task<Result<UnitPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("unit.read", cancellationToken))
        {
            return Result.Failure<UnitPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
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
            var rows = await store.ListAsync(size + 1, after, cancellationToken);
            var items = rows.Take(size).Select(UnitDto.Of).ToList();
            return Result.Success(new UnitPage(items, rows.Count > size ? Encode(items[^1].Id) : null));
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
