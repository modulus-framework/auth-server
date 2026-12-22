using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.UnitsGroups.Domain;

/// <summary>
/// A group of people (FR-ORG-003): organization-wide (<see cref="UnitId"/> null) or inside a unit, and nested at most <see cref="MaxDepth"/> levels deep without a cycle (AS-ORG-05). A child
/// has the scope of its parent. <see cref="Path"/> lists the ids from the root down, each followed by a slash, as for units.
/// </summary>
public sealed record Group(Guid Id, Guid? UnitId, Guid? ParentId, string Name, int Depth, string Path)
{
    public const int MaxDepth = 5;

    public const int MaxNameLength = 100;

    public static Result<Group> CreateRoot(Guid id, Guid? unitId, string? name) =>
        ValidName(name) is { } valid ? Result.Success(new Group(id, unitId, null, valid, 1, $"/{id}/")) : Result.Failure<Group>(NameInvalid);

    /// <param name="unitId">The scope the request names, if it names one: null or empty leaves the parent's, a value must be the parent's own.</param>
    public static Result<Group> CreateChild(Guid id, Group parent, Guid? unitId, string? name)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (ValidName(name) is not { } valid)
        {
            return Result.Failure<Group>(NameInvalid);
        }

        // No scope named: the parent's. A scope named must be the parent's own; an empty id names "the whole organization", which is the parent's only when it has no unit.
        if (unitId is { } named && (named == Guid.Empty ? parent.UnitId is not null : named != parent.UnitId))
        {
            return Result.Failure<Group>(ScopeMismatch);
        }

        return parent.Depth >= MaxDepth
            ? Result.Failure<Group>(TooDeep)
            : Result.Success(new Group(id, parent.UnitId, parent.Id, valid, parent.Depth + 1, parent.Path + id + "/"));
    }

    /// <summary>The group under another parent: not itself or one of its own groups, the same scope, and the deepest level below it stays within <see cref="MaxDepth"/>.</summary>
    public Result<Group> MoveUnder(Group parent, int subtreeHeight)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (parent.Id == Id || parent.Path.StartsWith(Path, StringComparison.Ordinal))
        {
            return Result.Failure<Group>(Error.Conflict("group.cycle", "A group cannot be moved under itself or under a group inside it."));
        }

        if (parent.UnitId != UnitId)
        {
            return Result.Failure<Group>(ScopeMismatch);
        }

        return parent.Depth + Math.Max(1, subtreeHeight) > MaxDepth
            ? Result.Failure<Group>(TooDeep)
            : Result.Success(this with { ParentId = parent.Id, Depth = parent.Depth + 1, Path = parent.Path + Id + "/" });
    }

    public Result<Group> MoveToRoot(int subtreeHeight) =>
        Math.Max(1, subtreeHeight) > MaxDepth ? Result.Failure<Group>(TooDeep) : Result.Success(this with { ParentId = null, Depth = 1, Path = $"/{Id}/" });

    public Result<Group> Rename(string? name) => ValidName(name) is { } valid ? Result.Success(this with { Name = valid }) : Result.Failure<Group>(NameInvalid);

    private static Error NameInvalid => Error.Validation("group.name_invalid", $"A name of 1 to {MaxNameLength} characters without control characters is required.");

    private static Error TooDeep => Error.Validation("group.too_deep", $"Groups may be at most {MaxDepth} levels deep.");

    private static Error ScopeMismatch => Error.Validation("group.scope_mismatch", "A group inside another is in the same scope: the same unit, or the whole organization.");

    private static string? ValidName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength || trimmed.Any(char.IsControl) ? null : trimmed;
    }
}
