using System.ComponentModel.DataAnnotations;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Configuration;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// How long rows that nothing needs any more are kept (FR-FND-010; owner, 2026-12-20: 30 days, on by default). The audit trail is separate and is never touched: an audit record leaves
/// the outbox only when the audit store has it.
/// </summary>
public sealed class OperationalRetentionOptions
{
    public const string Section = "Retention";

    public bool Enabled { get; set; } = true;

    /// <summary>Delivered and discarded outbox events, counted from when they were written.</summary>
    [Range(1, 3650)]
    public int OutboxDays { get; set; } = 30;

    /// <summary>Sign-in sessions, counted from when they ended or ran out.</summary>
    [Range(1, 3650)]
    public int EndedSessionDays { get; set; } = 30;
}

public readonly record struct OperationalPruneResult(long OutboxMessages, long Sessions, long IdempotencyKeys = 0);

/// <summary>
/// Deletes finished outbox rows, ended sessions and expired idempotency records in batches, each committing by itself, as <c>synvro_retention</c>. The database lets that identity delete nothing else: not a pending or
/// dead-lettered event, not an audit record missing from the store, not a session that is still alive, and nothing of an organization under legal hold. The conditions are repeated here so
/// that rows that must stay do not fill a batch and stop the run.
/// </summary>
public sealed partial class OperationalRetention(NpgsqlDataSource retention, OperationalRetentionOptions options, TimeProvider time, ILogger<OperationalRetention> logger, int batchSize = 5000)
{
    private static readonly Meter Meter = new("Synvro.Retention");

    private static readonly Counter<long> Pruned = Meter.CreateCounter<long>("synvro.retention.pruned.total", description: "Rows deleted by the operational retention job, by kind (outbox, session, idempotency)");

    // No FOR UPDATE: it would need the right to change the rows, which the role does not have. Two workers deleting the same rows is harmless.
    private const string OutboxSql =
        """
        DELETE FROM core.outbox_messages WHERE id IN (
          SELECT id FROM core.outbox_messages
          WHERE state IN ('Dispatched', 'Discarded') AND created_at < @cutoff
            AND (organization_id IS NULL OR NOT organizations.under_legal_hold(organization_id))
            AND (type <> ALL(@audit) OR audit.has_record(id, created_at))
          ORDER BY created_at LIMIT @batch)
        """;

    private const string SessionSql =
        """
        DELETE FROM sessions.sessions WHERE id IN (
          SELECT id FROM sessions.sessions
          WHERE LEAST(revoked_at, absolute_expires_at) < @cutoff AND NOT organizations.under_legal_hold(organization_id)
          ORDER BY LEAST(revoked_at, absolute_expires_at) LIMIT @batch)
        """;

    private const string IdempotencySql =
        """
        DELETE FROM core.idempotency_keys WHERE (organization_id, key) IN (
          SELECT organization_id, key FROM core.idempotency_keys
          WHERE created_at < @cutoff AND NOT organizations.under_legal_hold(organization_id)
          ORDER BY created_at LIMIT @batch)
        """;

    /// <returns>How many rows were deleted. Throws when the run could not finish; what earlier batches deleted stays deleted.</returns>
    public async Task<OperationalPruneResult> RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var messages = await DeleteAsync(OutboxSql, now.AddDays(-options.OutboxDays), "outbox", cancellationToken);
        var sessions = await DeleteAsync(SessionSql, now.AddDays(-options.EndedSessionDays), "session", cancellationToken);
        var keys = await DeleteAsync(IdempotencySql, now - IdempotencyLimits.Window, "idempotency", cancellationToken);
        LogDone(logger, messages, sessions, keys);
        return new OperationalPruneResult(messages, sessions, keys);
    }

    private async Task<long> DeleteAsync(string sql, DateTimeOffset cutoff, string kind, CancellationToken cancellationToken)
    {
        long total = 0;
        int deleted;
        do
        {
            await using var command = retention.CreateCommand(sql);
            command.Parameters.AddWithValue("cutoff", cutoff);
            command.Parameters.AddWithValue("batch", batchSize);
            if (sql == OutboxSql)
            {
                command.Parameters.AddWithValue("audit", new[] { AuditOutbox.Recorded, AuditOutbox.PlatformScopeEntered });
            }

            deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            total += deleted;
            Pruned.Add(deleted, new KeyValuePair<string, object?>("kind", kind));
        }
        while (deleted >= batchSize);

        return total;
    }

    [LoggerMessage(EventId = 110, Level = LogLevel.Information, Message = "Retention: deleted {Messages} outbox messages, {Sessions} ended sessions and {Keys} idempotency records")]
    private static partial void LogDone(ILogger logger, long messages, long sessions, long keys);
}

/// <summary>The Worker job: at start, then every hour.</summary>
internal sealed partial class OperationalRetentionService(OperationalRetention retention, IOptions<OperationalRetentionOptions> options, ILogger<OperationalRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await retention.RunAsync(stoppingToken);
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

    [LoggerMessage(EventId = 111, Level = LogLevel.Error, Message = "Operational retention failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}

public static class OperationalRetentionExtensions
{
    private const string Key = "Synvro.OperationalRetention";

    /// <summary>The Worker's job. <paramref name="retentionConnectionString"/> signs in as <c>synvro_retention</c> and is used by the deletion alone.</summary>
    public static IServiceCollection AddOperationalRetention(this IServiceCollection services, string retentionConnectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(retentionConnectionString);
        services.AddValidatedOptions<OperationalRetentionOptions>(OperationalRetentionOptions.Section);
        services.AddKeyedSingleton(Key, (_, _) => NpgsqlDataSource.Create(retentionConnectionString));
        services.AddSingleton(sp => new OperationalRetention(
            sp.GetRequiredKeyedService<NpgsqlDataSource>(Key), sp.GetRequiredService<IOptions<OperationalRetentionOptions>>().Value, TimeProvider.System, sp.GetRequiredService<ILogger<OperationalRetention>>()));
        services.AddHostedService<OperationalRetentionService>();
        return services;
    }
}
