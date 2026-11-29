using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Audit.Application;

namespace Synvro.Modules.Audit.Infrastructure;

public enum AuditCheckOutcome
{
    Passed,

    /// <summary>A broken record, or an anchor that contradicts the chain.</summary>
    Failed,

    /// <summary>The check could not run, so it says nothing about the chain.</summary>
    Unchecked,
}

/// <param name="AnchorsAvailable">False when no folder is set or it could not be read: the chains were then checked only against themselves.</param>
public sealed record AuditCheckReport(IReadOnlyDictionary<string, AuditCheckOutcome> Chains, bool AnchorsAvailable);

/// <summary>
/// Checks every chain, whole, against its anchors (FR-AUD-002; owner decision 2026-11-27). The chains are those the database or the anchor folder knows of, so that removing one from the
/// database does not remove it from the check. It reads as <c>synvro_platform</c> in a transaction it rolls back, and writes no audit record: nobody asked for it, and an hourly record
/// would grow the chains it checks.
/// </summary>
public sealed partial class AuditIntegrityCheck(NpgsqlDataSource dataSource, AuditAnchorOptions options, AuditMetrics metrics, TimeProvider time, ILogger<AuditIntegrityCheck> logger)
{
    private const int CommandTimeoutSeconds = 1800;

    private sealed record Session(NpgsqlConnection Connection, NpgsqlTransaction Transaction) : IDbSession
    {
        public Guid TransactionId { get; } = Guid.CreateVersion7();
    }

    /// <summary>Throws when the chains cannot be listed: then nothing was checked and the metrics stay as they were.</summary>
    public async Task<AuditCheckReport> RunAsync(CancellationToken cancellationToken)
    {
        var folder = new AnchorFolder(options, logger);
        var inFolder = folder.Scopes();
        var anchorsAvailable = inFolder is not null;
        var scopes = new SortedSet<string>(inFolder ?? [], StringComparer.Ordinal);
        scopes.UnionWith(await StoredScopesAsync(cancellationToken));

        var outcomes = new Dictionary<string, AuditCheckOutcome>(StringComparer.Ordinal);
        foreach (var scope in scopes)
        {
            try
            {
                var result = await VerifyAsync(folder, scope, cancellationToken);
                anchorsAvailable &= result.AnchorsAvailable;
                outcomes[scope] = result.Verified ? AuditCheckOutcome.Passed : AuditCheckOutcome.Failed;
                if (!result.Verified)
                {
                    LogBroken(logger, scope, result.Check.BrokenSeq, result.Check.BrokenId, result.Contradicted);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                outcomes[scope] = AuditCheckOutcome.Unchecked;
                LogUnchecked(logger, scope, ex.GetType().Name);
            }
        }

        var report = new AuditCheckReport(outcomes, anchorsAvailable);
        metrics.Checked(report, time.GetUtcNow());
        if (!anchorsAvailable)
        {
            LogWithoutAnchors(logger);
        }

        var failed = outcomes.Values.Count(o => o == AuditCheckOutcome.Failed);
        var notChecked = outcomes.Values.Count(o => o == AuditCheckOutcome.Unchecked);
        LogDone(logger, outcomes.Count, failed, notChecked);
        return report;
    }

    private async Task<ChainVerification> VerifyAsync(AnchorFolder folder, string scope, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await BeginAsync(connection, cancellationToken);
        var store = new PostgresAuditChainStore(new Session(connection, transaction), platformScope: null, CommandTimeoutSeconds);
        return await new ChainVerifier(store, folder).VerifyAsync(scope, from: null, to: null, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> StoredScopesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await BeginAsync(connection, cancellationToken);
        await using var query = new NpgsqlCommand(
            "SELECT scope_key FROM audit.chain_heads UNION SELECT scope_key FROM audit.anchors UNION SELECT scope_key FROM audit.audit_events", connection, transaction)
        {
            CommandTimeout = CommandTimeoutSeconds,
        };
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var scopes = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            scopes.Add(reader.GetString(0));
        }

        return scopes;
    }

    private static async Task<NpgsqlTransaction> BeginAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", connection, transaction);
        await role.ExecuteNonQueryAsync(cancellationToken);
        return transaction;
    }

    [LoggerMessage(EventId = 66, Level = LogLevel.Critical, Message = "AuditChainBreak: chain {Chain} failed the integrity check (first broken record {BrokenSeq}, id {BrokenId}; anchors contradict it: {Contradicted})")]
    private static partial void LogBroken(ILogger logger, string chain, long? brokenSeq, Guid? brokenId, bool contradicted);

    [LoggerMessage(EventId = 67, Level = LogLevel.Error, Message = "Audit chain {Chain} could not be checked: {ErrorType}")]
    private static partial void LogUnchecked(ILogger logger, string chain, string errorType);

    [LoggerMessage(EventId = 68, Level = LogLevel.Warning, Message = "The audit chains were checked without anchors: a rewritten chain is not detected")]
    private static partial void LogWithoutAnchors(ILogger logger);

    [LoggerMessage(EventId = 69, Level = LogLevel.Information, Message = "Audit integrity check: {Chains} chains, {Failed} failed, {Unchecked} not checked")]
    private static partial void LogDone(ILogger logger, int chains, int failed, int @unchecked);
}

/// <summary>The Worker job: at start, then every hour (owner decision 2026-11-27).</summary>
internal sealed partial class AuditIntegrityService(AuditIntegrityCheck check, ILogger<AuditIntegrityService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await check.RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogRunFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 70, Level = LogLevel.Error, Message = "The audit integrity check did not run: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}
