using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.UnitsGroups.Domain;

/// <summary>States of a unit (data-model.md, <c>units.units.status</c>).</summary>
public enum UnitStatus
{
    Active,
    Disabled,
}

/// <summary>
/// A unit of an organization (FR-ORG-001): a node of a tree at most <see cref="MaxDepth"/> levels deep. A root is level 1. <see cref="Path"/> lists the ids from the root down, each
/// followed by a slash, so a unit lies below another when its path starts with the other's. Values are immutable: every change returns the changed copy.
/// </summary>
public sealed record Unit(Guid Id, Guid? ParentId, string Name, UnitStatus Status, int Depth, string Path)
{
    /// <summary>The deepest level a unit may have (spec 005, decided with the data model).</summary>
    public const int MaxDepth = 5;

    public const int MaxNameLength = 100;

    public static Result<Unit> CreateRoot(Guid id, string? name) =>
        ValidName(name) is { } valid ? Result.Success(new Unit(id, null, valid, UnitStatus.Active, 1, $"/{id}/")) : Result.Failure<Unit>(NameInvalid);

    public static Result<Unit> CreateChild(Guid id, Unit parent, string? name)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (ValidName(name) is not { } valid)
        {
            return Result.Failure<Unit>(NameInvalid);
        }

        if (parent.Status == UnitStatus.Disabled)
        {
            return Result.Failure<Unit>(Error.Conflict("unit.disabled", "A unit cannot be added below a disabled unit."));
        }

        return parent.Depth >= MaxDepth
            ? Result.Failure<Unit>(TooDeep)
            : Result.Success(new Unit(id, parent.Id, valid, UnitStatus.Active, parent.Depth + 1, parent.Path + id + "/"));
    }

    /// <summary>
    /// The unit under another parent. <paramref name="subtreeHeight"/> is the number of levels of the subtree that moves with it (1 when it has no unit below). Descendants keep their
    /// place relative to it: their depth and path are recomputed by the caller from the result.
    /// </summary>
    public Result<Unit> MoveUnder(Unit parent, int subtreeHeight)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (parent.Id == Id || parent.Path.StartsWith(Path, StringComparison.Ordinal))
        {
            return Result.Failure<Unit>(Error.Conflict("unit.cycle", "A unit cannot be moved under itself or under one of its own units."));
        }

        if (parent.Status == UnitStatus.Disabled)
        {
            return Result.Failure<Unit>(Error.Conflict("unit.disabled", "A unit cannot be moved below a disabled unit."));
        }

        return parent.Depth + Math.Max(1, subtreeHeight) > MaxDepth
            ? Result.Failure<Unit>(TooDeep)
            : Result.Success(this with { ParentId = parent.Id, Depth = parent.Depth + 1, Path = parent.Path + Id + "/" });
    }

    public Result<Unit> MoveToRoot(int subtreeHeight) =>
        Math.Max(1, subtreeHeight) > MaxDepth ? Result.Failure<Unit>(TooDeep) : Result.Success(this with { ParentId = null, Depth = 1, Path = $"/{Id}/" });

    public Result<Unit> Rename(string? name) => ValidName(name) is { } valid ? Result.Success(this with { Name = valid }) : Result.Failure<Unit>(NameInvalid);

    public Unit Disable() => this with { Status = UnitStatus.Disabled };

    public Unit Enable() => this with { Status = UnitStatus.Active };

    private static Error NameInvalid => Error.Validation("unit.name_invalid", $"A name of 1 to {MaxNameLength} characters without control characters is required.");

    private static Error TooDeep => Error.Validation("unit.too_deep", $"Units may be at most {MaxDepth} levels deep.");

    private static string? ValidName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength || trimmed.Any(char.IsControl) ? null : trimmed;
    }
}
