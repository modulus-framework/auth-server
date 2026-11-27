using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.Modules.Audit.Application;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>
/// Writes today's anchor of every chain (FR-AUD-002, ADR-010): the file first, then the row that says it was written. A chain that already has today's row is left alone even when its file
/// is gone, because writing it again would replace the evidence with whatever the database holds now. It reads and writes across organizations as <c>synvro_platform</c>, and touches only
/// chain heads and anchors.
/// </summary>
public sealed partial class AuditAnchorExporter(NpgsqlDataSource dataSource, AuditAnchorOptions options, TimeProvider time, ILogger<AuditAnchorExporter> logger)
{
    private sealed record Head(string Scope, long LastSeq, string Hash);

    /// <returns>True when every chain has today's anchor.</returns>
    public async Task<bool> ExportAsync(CancellationToken cancellationToken)
    {
        var folder = new AnchorFolder(options, logger);
        folder.Root();
        var now = time.GetUtcNow();
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var complete = true;

        foreach (var head in await PendingAsync(day, cancellationToken))
        {
            try
            {
                var (exists, anchor) = await folder.FindAsync(head.Scope, day, cancellationToken);
                if (!exists)
                {
                    anchor = new AuditAnchor(head.Scope, day, head.LastSeq, head.Hash);
                    await folder.WriteAsync(anchor, now, cancellationToken);
                }

                if (anchor is null)
                {
                    complete = false;
                    LogUnusable(logger, head.Scope);
                    continue;
                }

                // A file without its row: the run before this one stopped between the two. The row repeats the file.
                await RecordAsync(anchor, now, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NpgsqlException)
            {
                complete = false;
                LogFailed(logger, head.Scope, ex.GetType().Name);
            }
        }

        return complete;
    }

    private static async Task<NpgsqlTransaction> BeginAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", connection, transaction);
        await role.ExecuteNonQueryAsync(cancellationToken);
        return transaction;
    }

    private async Task<IReadOnlyList<Head>> PendingAsync(DateOnly day, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await BeginAsync(connection, cancellationToken);
        await using var query = new NpgsqlCommand(
            """
            SELECT h.scope_key, h.last_seq, encode(h.last_hash, 'hex') FROM audit.chain_heads h
            WHERE h.last_seq > 0 AND NOT EXISTS (SELECT 1 FROM audit.anchors a WHERE a.scope_key = h.scope_key AND a.day = @day)
            ORDER BY h.scope_key
            """,
            connection,
            transaction);
        query.Parameters.AddWithValue("day", day);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var heads = new List<Head>();
        while (await reader.ReadAsync(cancellationToken))
        {
            heads.Add(new Head(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        }

        return heads;
    }

    private async Task RecordAsync(AuditAnchor anchor, DateTimeOffset exportedAt, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await BeginAsync(connection, cancellationToken);
        await using var insert = new NpgsqlCommand(
            "INSERT INTO audit.anchors (day, scope_key, last_seq, anchor_hash, exported_at) VALUES (@day, @scope, @seq, decode(@hash, 'hex'), @at) ON CONFLICT (day, scope_key) DO NOTHING",
            connection,
            transaction);
        insert.Parameters.AddWithValue("day", anchor.Day);
        insert.Parameters.AddWithValue("scope", anchor.Scope);
        insert.Parameters.AddWithValue("seq", anchor.LastSeq);
        insert.Parameters.AddWithValue("hash", anchor.Hash);
        insert.Parameters.AddWithValue("at", exportedAt.ToUniversalTime());
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    [LoggerMessage(EventId = 62, Level = LogLevel.Error, Message = "No audit anchor for chain {Chain}: today's file exists and cannot be used")]
    private static partial void LogUnusable(ILogger logger, string chain);

    [LoggerMessage(EventId = 63, Level = LogLevel.Error, Message = "No audit anchor for chain {Chain}: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, string chain, string errorType);
}

/// <summary>The Worker job: every hour, until each chain has the day's anchor. A new day, a failure or a new chain is picked up at the next run.</summary>
internal sealed partial class AuditAnchorService(AuditAnchorExporter exporter, AuditAnchorOptions options, AuditMetrics metrics, ILogger<AuditAnchorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Directory is null)
        {
            LogOff(logger);
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                if (await exporter.ExportAsync(stoppingToken))
                {
                    metrics.AnchorsExported(TimeProvider.System.GetUtcNow());
                }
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

    [LoggerMessage(EventId = 64, Level = LogLevel.Warning, Message = "No audit anchors are exported: setting 'Audit:Anchors:Directory' is not set. A rewritten audit chain cannot be detected")]
    private static partial void LogOff(ILogger logger);

    [LoggerMessage(EventId = 65, Level = LogLevel.Error, Message = "The audit anchor export failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}
