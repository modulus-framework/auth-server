using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Retention of operational identity data (FR-OID-008, AS-OID-11). Defaults are the owner's decision: dead tokens 30 days after they became inactive, revoked authorizations 90 days.
/// This is separate from security audit-log retention, which this job never touches.
/// </summary>
public sealed class RetentionOptions
{
    public const string Section = "Protocol:Retention";

    public bool Enabled { get; set; } = true;

    [Range(1, 3650)]
    public int TokenRetentionDays { get; set; } = 30;

    [Range(1, 3650)]
    public int AuthorizationRetentionDays { get; set; } = 90;

    [Range(1, 168)]
    public int IntervalHours { get; set; } = 24;

    [Range(1, 100_000)]
    public int BatchSize { get; set; } = 1000;
}

public readonly record struct PruneResult(long Tokens, long Authorizations);

internal static class RetentionMetrics
{
    public static readonly Meter Meter = new("Synvro.Protocol.Retention");
    public static readonly Counter<long> Pruned = Meter.CreateCounter<long>("synvro.protocol.retention.pruned.total", description: "Rows deleted by the retention job, by kind (token, authorization)");
    public static readonly Counter<long> Runs = Meter.CreateCounter<long>("synvro.protocol.retention.runs.total", description: "Retention runs by outcome (completed, skipped, failed)");
    public static readonly Counter<long> OrganizationFailures = Meter.CreateCounter<long>("synvro.protocol.retention.organization_failures.total", description: "Organizations whose sweep failed");
    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("synvro.protocol.retention.run.duration.seconds", "s", "Duration of a full retention run");
}

/// <summary>
/// Deletes dead rows of one organization in batches, each batch its own transaction with <c>app.organization_id</c> set (row-level security applies; the role cannot see other organizations).
/// Idempotent: a repeat finds nothing new. Rows are claimed with <c>FOR UPDATE SKIP LOCKED</c>, so even two concurrent sweeps never fight over a row.
/// <list type="bullet">
/// <item>Tokens: only when dead (not valid, or expired) <b>and</b> expired or without expiry <b>and</b> inactive longer than the token retention. A valid or unexpired token is never deleted.</item>
/// <item>Authorizations: only when they have no token left at all (tokens go first, by their own retention) and either are revoked/inactive for longer than the authorization retention,
/// or are valid ad-hoc ones older than that with nothing left to carry. A valid permanent authorization is never deleted for age.</item>
/// </list>
/// Inactive time is stamped by the database when the status leaves <c>valid</c> (migration 0004), or is the expiry if that came first.
/// </summary>
public sealed class ProtocolPruner(NpgsqlDataSource dataSource)
{
    private const string TokenSql =
        """
        WITH doomed AS (
          SELECT id FROM protocol.oidc_tokens
          WHERE organization_id = @org
            AND (status IS DISTINCT FROM 'valid' OR expiration_date < @now)
            AND (expiration_date IS NULL OR expiration_date < @now)
            AND LEAST(inactive_at, expiration_date) < @cutoff
          ORDER BY id LIMIT @batch FOR UPDATE SKIP LOCKED)
        DELETE FROM protocol.oidc_tokens t USING doomed d WHERE t.id = d.id
        """;

    private const string AuthorizationSql =
        """
        WITH doomed AS (
          SELECT a.id FROM protocol.oidc_authorizations a
          WHERE a.organization_id = @org
            AND NOT EXISTS (SELECT 1 FROM protocol.oidc_tokens t WHERE t.authorization_id = a.id)
            AND ((a.status IS DISTINCT FROM 'valid' AND a.inactive_at < @cutoff)
              OR (a.status = 'valid' AND a.type = 'ad-hoc' AND a.creation_date < @cutoff))
          ORDER BY a.id LIMIT @batch FOR UPDATE OF a SKIP LOCKED)
        DELETE FROM protocol.oidc_authorizations x USING doomed d WHERE x.id = d.id
        """;

    public async Task<PruneResult> PruneAsync(Guid organizationId, RetentionOptions options, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (organizationId == Guid.Empty)
        {
            throw new ArgumentException("An organization is required.", nameof(organizationId));
        }

        var tokens = await DeleteAsync(TokenSql, organizationId, now, now.AddDays(-options.TokenRetentionDays), options.BatchSize, cancellationToken);
        var authorizations = await DeleteAsync(AuthorizationSql, organizationId, now, now.AddDays(-options.AuthorizationRetentionDays), options.BatchSize, cancellationToken);
        return new PruneResult(tokens, authorizations);
    }

    private async Task<long> DeleteAsync(string sql, Guid organizationId, DateTimeOffset now, DateTimeOffset cutoff, int batch, CancellationToken cancellationToken)
    {
        long total = 0;
        int deleted;
        do
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var scope = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, transaction))
            {
                scope.Parameters.AddWithValue("org", organizationId.ToString());
                await scope.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("org", organizationId);
            command.Parameters.AddWithValue("now", now);
            command.Parameters.AddWithValue("cutoff", cutoff);
            command.Parameters.AddWithValue("batch", batch);
            deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            total += deleted;
        }
        while (deleted >= batch);

        return total;
    }
}

/// <summary>One retention run over all organizations, guarded by a PostgreSQL advisory lock so only one worker instance sweeps at a time; the others skip the run.</summary>
public sealed partial class TokenRetentionRunner(NpgsqlDataSource dataSource, IOrganizationLister organizations, ProtocolPruner pruner, TimeProvider time, ILogger<TokenRetentionRunner> logger)
{
    public const long LockKey = 0x5359_4E56_5254_0001;

    /// <returns>The totals, or null when another instance holds the lock.</returns>
    public async Task<PruneResult?> RunOnceAsync(RetentionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var started = Stopwatch.GetTimestamp();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var attempt = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection))
        {
            attempt.Parameters.AddWithValue("key", LockKey);
            if (!(bool)(await attempt.ExecuteScalarAsync(cancellationToken))!)
            {
                RetentionMetrics.Runs.Add(1, new KeyValuePair<string, object?>("outcome", "skipped"));
                LogSkipped(logger);
                return null;
            }
        }

        try
        {
            long tokens = 0, authorizations = 0;
            var failed = 0;
            foreach (var organization in await organizations.ListIdsAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var result = await pruner.PruneAsync(organization, options, time.GetUtcNow(), cancellationToken);
                    tokens += result.Tokens;
                    authorizations += result.Authorizations;
                    RetentionMetrics.Pruned.Add(result.Tokens, new KeyValuePair<string, object?>("kind", "token"));
                    RetentionMetrics.Pruned.Add(result.Authorizations, new KeyValuePair<string, object?>("kind", "authorization"));
                    LogOrganization(logger, organization, result.Tokens, result.Authorizations);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One organization must not block the others; it is retried on the next run.
                    failed++;
                    RetentionMetrics.OrganizationFailures.Add(1);
                    LogOrganizationFailed(logger, organization, ex.GetType().Name);
                }
            }

            var elapsed = Stopwatch.GetElapsedTime(started);
            RetentionMetrics.Duration.Record(elapsed.TotalSeconds);
            RetentionMetrics.Runs.Add(1, new KeyValuePair<string, object?>("outcome", failed == 0 ? "completed" : "failed"));
            LogCompleted(logger, tokens, authorizations, failed, elapsed.TotalMilliseconds);
            return new PruneResult(tokens, authorizations);
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
            release.Parameters.AddWithValue("key", LockKey);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Retention pruned organization {OrganizationId}: {Tokens} tokens, {Authorizations} authorizations")]
    private static partial void LogOrganization(ILogger logger, Guid organizationId, long tokens, long authorizations);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Retention failed for organization {OrganizationId}: {ErrorType}")]
    private static partial void LogOrganizationFailed(ILogger logger, Guid organizationId, string errorType);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Retention run completed: {Tokens} tokens, {Authorizations} authorizations, {Failed} organizations failed, {ElapsedMs:F0} ms")]
    private static partial void LogCompleted(ILogger logger, long tokens, long authorizations, int failed, double elapsedMs);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Retention run skipped: another instance holds the lock")]
    private static partial void LogSkipped(ILogger logger);
}

/// <summary>Runs <see cref="TokenRetentionRunner"/> at start and then every <see cref="RetentionOptions.IntervalHours"/>; never throws into the host.</summary>
internal sealed partial class TokenRetentionService(TokenRetentionRunner runner, Microsoft.Extensions.Options.IOptions<RetentionOptions> options, ILogger<TokenRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(settings.IntervalHours));
        do
        {
            try
            {
                await runner.RunOnceAsync(settings, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                RetentionMetrics.Runs.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));
                LogFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "Retention run failed: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, string errorType);
}

public static class RetentionExtensions
{
    /// <summary>Registers the pruner and the 24-hour worker. Needs <c>NpgsqlDataSource</c> and an <see cref="IOrganizationLister"/>; for worker hosts only.</summary>
    public static IServiceCollection AddProtocolRetention(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddValidatedOptions<RetentionOptions>(RetentionOptions.Section);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ProtocolPruner>();
        services.AddSingleton<TokenRetentionRunner>();
        services.AddHostedService<TokenRetentionService>();
        return services;
    }
}
