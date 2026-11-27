using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Application;

/// <summary>
/// FR-AUD-002: check the chain of the organization of the request, or the platform chain (owner decision 2026-11-27: platform callers only). It changes nothing but is a command, because
/// the contract audits it. The two have different actions, so that the record says which chain was checked.
/// </summary>
public sealed record VerifyAuditChainCommand(bool PlatformChain, DateTimeOffset? From, DateTimeOffset? To)
    : ICommand<VerifyResultDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<VerifyResultDto>
{
    string IPermissionGuarded.Permission => "audit.verify";

    string IAuditedCommand.AuditAction => PlatformChain ? "audit.verify_platform" : "audit.verify";

    AuditDetails IAuditedCommand<VerifyResultDto>.Audit(VerifyResultDto response, OrganizationId? organization) =>
        PlatformChain ? AuditDetails.NoTarget : AuditDetails.OnOrganization(organization);
}

public sealed class VerifyAuditChainHandler(
    IAuditChainStore store, IAnchorReader anchorReader, IPlatformCaller platform, IOrganizationContextAccessor context, IClock clock)
    : ICommandHandler<VerifyAuditChainCommand, VerifyResultDto>
{
    public async Task<Result<VerifyResultDto>> HandleAsync(VerifyAuditChainCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var to = command.To ?? clock.UtcNow;
        var from = command.From ?? DateTimeOffset.UnixEpoch;
        if (command.From > to)
        {
            return Result.Failure<VerifyResultDto>(Error.Validation("audit.range_invalid", "'from' must not be after 'to'."));
        }

        string scope;
        if (command.PlatformChain)
        {
            // Tenant roles carry audit.verify, so the permission alone must not open the platform chain.
            if (!await platform.IsPlatformCallerAsync(cancellationToken))
            {
                return Result.Failure<VerifyResultDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
            }

            await store.EnterPlatformScopeAsync(cancellationToken);
            scope = AuditChains.Platform;
        }
        else
        {
            scope = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.ToString();
        }

        // Rows before files: the Worker writes a file before its row, so the other order could take an export that happens in between for a removed file.
        var rows = await store.ExportedAsync(scope, cancellationToken);
        var files = await anchorReader.ReadAsync(scope, cancellationToken);
        var exported = files.Available ? rows : [];
        var span = await store.SpanAsync(scope, command.From, command.To, cancellationToken);

        // Only an anchor at or after a record vouches for it, so the check goes on to the first one at or after the range.
        if (span.Last is { } last)
        {
            var next = files.Anchors.Select(a => a.LastSeq).Concat(exported.Select(e => e.LastSeq)).Where(s => s >= last).DefaultIfEmpty(last).Min();
            span = span with { Last = next };
        }

        var check = await store.CheckAsync(scope, span, cancellationToken);
        var comparison = AnchorComparison.Of(span, check, files, exported);
        var hashes = await store.HashesAsync(scope, comparison.Relevant.Select(a => a.LastSeq).Distinct().ToList(), cancellationToken);
        var contradicted = comparison.IsContradicted(hashes);

        return Result.Success(new VerifyResultDto(
            check.BrokenSeq is null && !contradicted,
            from,
            to,
            check.Checked,
            check.BrokenId,
            comparison.Relevant.Count > 0 && !contradicted));
    }
}

/// <summary>What the anchors say about a checked span. An anchor vouches for its record only if the check reached that record without finding anything broken.</summary>
internal sealed record AnchorComparison(IReadOnlyList<AuditAnchor> Relevant, bool FileMissingOrUnreadable, long? BrokenSeq)
{
    public static AnchorComparison Of(ChainSpan span, ChainCheck check, AnchorFiles files, IReadOnlyList<ExportedAnchor> exported)
    {
        bool InSpan(long seq) => seq >= span.First && (span.Last is not { } last || seq <= last);

        var days = files.Anchors.Select(a => a.Day).ToHashSet();
        var removed = exported.Any(e => InSpan(e.LastSeq) && !days.Contains(e.Day));
        return new(files.Anchors.Where(a => InSpan(a.LastSeq)).ToList(), removed || files.Unreadable > 0, check.BrokenSeq);
    }

    public bool IsContradicted(IReadOnlyDictionary<long, string> storedHashes) =>
        FileMissingOrUnreadable
        || Relevant.Any(a => a.LastSeq >= BrokenSeq || !storedHashes.TryGetValue(a.LastSeq, out var hash) || !string.Equals(hash, a.Hash, StringComparison.Ordinal));
}
