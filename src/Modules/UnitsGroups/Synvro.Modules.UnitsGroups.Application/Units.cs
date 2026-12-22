using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.UnitsGroups.Domain;

namespace Synvro.Modules.UnitsGroups.Application;

/// <summary>A unit as the API shows it (FR-ORG-001).</summary>
public sealed record UnitDto(Guid Id, Guid? ParentId, string Name, string Status, int Depth)
{
    public static UnitDto Of(Unit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return new(unit.Id, unit.ParentId, unit.Name, unit.Status.ToString(), unit.Depth);
    }
}

/// <summary>Persistence port. Every call runs inside the command's unit of work, with the organization set for row-level security.</summary>
public interface IUnitStore
{
    /// <summary>False when a sibling already has the name (ignoring case).</summary>
    Task<bool> AddAsync(Guid organizationId, Unit unit, CancellationToken cancellationToken);

    Task<Unit?> FindAsync(Guid unitId, CancellationToken cancellationToken);

    /// <summary>The levels of the subtree of a unit: 1 when nothing is below it.</summary>
    Task<int> SubtreeHeightAsync(Unit unit, CancellationToken cancellationToken);

    /// <summary>False when a sibling already has the name (ignoring case).</summary>
    Task<bool> UpdateAsync(Unit unit, CancellationToken cancellationToken);

    /// <summary>The unit with the new parent, depth and path, and every unit below it moved along. False when a sibling at the new place has the name.</summary>
    Task<bool> MoveAsync(Unit before, Unit after, CancellationToken cancellationToken);
}

internal static class UnitErrors
{
    public static Error NotFound => Error.NotFound("unit.not_found", "No such unit.");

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
            if (await store.FindAsync(parentId, cancellationToken) is not { } parent)
            {
                return Result.Failure<UnitDto>(UnitErrors.NotFound);
            }

            created = Unit.CreateChild(id, parent, command.Name);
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

/// <summary>FR-ORG-001: change the name of a unit.</summary>
public sealed record RenameUnitCommand(Guid UnitId, string? Name)
    : ICommand<UnitDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UnitDto>
{
    string IPermissionGuarded.Permission => "unit.update";

    string IAuditedCommand.AuditAction => "unit.rename";

    AuditDetails IAuditedCommand<UnitDto>.Audit(UnitDto response, OrganizationId? organization) => AuditDetails.On("unit", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class RenameUnitHandler(IUnitStore store) : ICommandHandler<RenameUnitCommand, UnitDto>
{
    public async Task<Result<UnitDto>> HandleAsync(RenameUnitCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.UnitId, cancellationToken) is not { } unit)
        {
            return Result.Failure<UnitDto>(UnitErrors.NotFound);
        }

        var renamed = unit.Rename(command.Name);
        if (renamed.IsFailure)
        {
            return Result.Failure<UnitDto>(renamed.Error);
        }

        return await store.UpdateAsync(renamed.Value, cancellationToken) ? Result.Success(UnitDto.Of(renamed.Value)) : Result.Failure<UnitDto>(UnitErrors.NameTaken);
    }
}

/// <summary>FR-ORG-001, AS-ORG-01: move a unit, with everything below it, under another unit, or to the top when <see cref="NewParentId"/> is null.</summary>
public sealed record MoveUnitCommand(Guid UnitId, Guid? NewParentId)
    : ICommand<UnitDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UnitDto>
{
    string IPermissionGuarded.Permission => "unit.update";

    string IAuditedCommand.AuditAction => "unit.move";

    AuditDetails IAuditedCommand<UnitDto>.Audit(UnitDto response, OrganizationId? organization) => AuditDetails.On("unit", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class MoveUnitHandler(IUnitStore store) : ICommandHandler<MoveUnitCommand, UnitDto>
{
    public async Task<Result<UnitDto>> HandleAsync(MoveUnitCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.UnitId, cancellationToken) is not { } unit)
        {
            return Result.Failure<UnitDto>(UnitErrors.NotFound);
        }

        var height = await store.SubtreeHeightAsync(unit, cancellationToken);
        Result<Unit> moved;
        if (command.NewParentId is { } parentId)
        {
            if (await store.FindAsync(parentId, cancellationToken) is not { } parent)
            {
                return Result.Failure<UnitDto>(UnitErrors.NotFound);
            }

            moved = unit.MoveUnder(parent, height);
        }
        else
        {
            moved = unit.MoveToRoot(height);
        }

        if (moved.IsFailure)
        {
            return Result.Failure<UnitDto>(moved.Error);
        }

        return await store.MoveAsync(unit, moved.Value, cancellationToken) ? Result.Success(UnitDto.Of(moved.Value)) : Result.Failure<UnitDto>(UnitErrors.NameTaken);
    }
}

/// <summary>FR-ORG-001: disable a unit (nothing can be added below it), or enable it again.</summary>
public sealed record SetUnitStatusCommand(Guid UnitId, bool Disabled)
    : ICommand<UnitDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UnitDto>
{
    string IPermissionGuarded.Permission => "unit.update";

    string IAuditedCommand.AuditAction => Disabled ? "unit.disable" : "unit.enable";

    AuditDetails IAuditedCommand<UnitDto>.Audit(UnitDto response, OrganizationId? organization) => AuditDetails.On("unit", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class SetUnitStatusHandler(IUnitStore store) : ICommandHandler<SetUnitStatusCommand, UnitDto>
{
    public async Task<Result<UnitDto>> HandleAsync(SetUnitStatusCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.UnitId, cancellationToken) is not { } unit)
        {
            return Result.Failure<UnitDto>(UnitErrors.NotFound);
        }

        var changed = command.Disabled ? unit.Disable() : unit.Enable();
        await store.UpdateAsync(changed, cancellationToken);
        return Result.Success(UnitDto.Of(changed));
    }
}
