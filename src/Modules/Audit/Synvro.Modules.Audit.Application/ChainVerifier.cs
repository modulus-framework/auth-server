namespace Synvro.Modules.Audit.Application;

/// <summary>What a check of a chain found. <paramref name="Compared"/>: at least one anchor of the checked records was there to compare.</summary>
public sealed record ChainVerification(ChainCheck Check, bool Contradicted, bool Compared, bool AnchorsAvailable)
{
    public bool Verified => Check.BrokenSeq is null && !Contradicted;

    public bool AnchorMatch => Compared && !Contradicted;
}

/// <summary>The one check of a chain against its anchors (FR-AUD-002), for <c>audit:verify</c> and the Worker's job. The caller's rights decide which chains the store can read.</summary>
public sealed class ChainVerifier(IAuditChainStore store, IAnchorReader anchorReader)
{
    public async Task<ChainVerification> VerifyAsync(string scope, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken)
    {
        // Rows before files: the Worker writes a file before its row, so the other order could take an export that happens in between for a removed file.
        var rows = await store.ExportedAsync(scope, cancellationToken);
        var files = await anchorReader.ReadAsync(scope, cancellationToken);
        var exported = files.Available ? rows : [];
        var span = await store.SpanAsync(scope, from, to, cancellationToken);

        // Only an anchor at or after a record vouches for it, so the check goes on to the first one at or after the range.
        if (span.Last is { } last)
        {
            var next = files.Anchors.Select(a => a.LastSeq).Concat(exported.Select(e => e.LastSeq)).Where(s => s >= last).DefaultIfEmpty(last).Min();
            span = span with { Last = next };
        }

        var check = await store.CheckAsync(scope, span, cancellationToken);
        var comparison = AnchorComparison.Of(span, check, files, exported);
        var hashes = await store.HashesAsync(scope, comparison.Relevant.Select(a => a.LastSeq).Distinct().ToList(), cancellationToken);
        return new ChainVerification(check, comparison.IsContradicted(hashes), comparison.Relevant.Count > 0, files.Available);
    }
}
