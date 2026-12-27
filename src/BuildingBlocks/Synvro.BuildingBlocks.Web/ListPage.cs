namespace Synvro.BuildingBlocks.Web;

/// <summary>A page of a list, as the contracts write it.</summary>
public sealed record ListPage<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>A list that has no pages.</summary>
public sealed record ItemList<T>(IReadOnlyList<T> Items);
