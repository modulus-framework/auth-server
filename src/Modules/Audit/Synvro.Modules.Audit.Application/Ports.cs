namespace Synvro.Modules.Audit.Application;

public static class AuditChains
{
    /// <summary>The chain of the records without an organization. An organization's chain is named by its id.</summary>
    public const string Platform = "platform";
}

/// <summary>The head of a chain on a day, as kept outside the database (FR-AUD-002, ADR-010). <paramref name="Hash"/> is lower-case hex.</summary>
public sealed record AuditAnchor(string Scope, DateOnly Day, long LastSeq, string Hash);

/// <summary>That the database says an anchor was exported. It shows that a file was removed; it is not evidence of what the file held.</summary>
public sealed record ExportedAnchor(DateOnly Day, long LastSeq);

/// <param name="Available">False when no folder is set or it cannot be read: then nothing can be compared, which is not the same as a contradiction.</param>
/// <param name="Unreadable">Files named for the chain that do not hold its anchor.</param>
public sealed record AnchorFiles(bool Available, IReadOnlyList<AuditAnchor> Anchors, int Unreadable)
{
    public static AnchorFiles Unavailable { get; } = new(false, [], 0);
}

public interface IAnchorReader
{
    Task<AnchorFiles> ReadAsync(string scope, CancellationToken cancellationToken);
}

/// <summary>The records to check: from <paramref name="First"/> to <paramref name="Last"/> by sequence number, or to the head of the chain when <paramref name="Last"/> is null.</summary>
public sealed record ChainSpan(long First, long? Last);

/// <param name="BrokenSeq">The first record that does not hold, or null.</param>
/// <param name="BrokenId">Its id; null when that record is gone.</param>
public sealed record ChainCheck(long Checked, long? BrokenSeq, Guid? BrokenId);

/// <summary>The stored chains, read inside the current unit of work with the caller's rights.</summary>
public interface IAuditChainStore
{
    /// <summary>Opens the platform chain to this unit of work (and records that it was opened).</summary>
    Task EnterPlatformScopeAsync(CancellationToken cancellationToken);

    /// <summary>The records of the time range with the record on each side of it, so that records removed at its edges or from all of it are missed.</summary>
    Task<ChainSpan> SpanAsync(string scope, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken);

    Task<ChainCheck> CheckAsync(string scope, ChainSpan span, CancellationToken cancellationToken);

    /// <summary>The stored hashes (lower-case hex) of those of the records that exist.</summary>
    Task<IReadOnlyDictionary<long, string>> HashesAsync(string scope, IReadOnlyCollection<long> sequences, CancellationToken cancellationToken);

    Task<IReadOnlyList<ExportedAnchor>> ExportedAsync(string scope, CancellationToken cancellationToken);
}
