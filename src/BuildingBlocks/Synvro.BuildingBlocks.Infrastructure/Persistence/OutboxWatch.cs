using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>What the Worker reports about the outbox, for the lag and dead letter alerts (FR-OPS-003). No labels: counts and ages only. A gauge is absent until known.</summary>
public sealed class OutboxMetrics : IDisposable
{
    private readonly Meter _meter = new("Synvro.Outbox");
    private double? _oldestPendingSeconds;
    private long? _deadLettered;
    private long? _ranAt;

    public OutboxMetrics()
    {
        _meter.CreateObservableGauge("synvro.outbox.oldest_pending.age.seconds", () => Measured(_oldestPendingSeconds), unit: null, "Age of the oldest event not yet dispatched, 0 with none");
        _meter.CreateObservableGauge("synvro.outbox.dead_lettered", () => Measured(_deadLettered), unit: null, "Events that were given up and wait in the dead letter state");
        _meter.CreateObservableGauge("synvro.outbox.watch.last_success.timestamp.seconds", () => Measured(_ranAt), unit: null, "When the outbox was last looked at");
    }

    public void Counted(double oldestPendingSeconds, long deadLettered, DateTimeOffset at)
    {
        lock (_meter)
        {
            _oldestPendingSeconds = oldestPendingSeconds;
            _deadLettered = deadLettered;
            _ranAt = at.ToUnixTimeSeconds();
        }
    }

    private Measurement<T>[] Measured<T>(T? value)
        where T : struct
    {
        lock (_meter)
        {
            return value is { } known ? [new Measurement<T>(known)] : [];
        }
    }

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// Looks at every organization's outbox as <c>synvro_platform</c> in a read only transaction it rolls back, and writes no audit record: it reads two numbers, no event. It runs in the Worker,
/// so that a web host whose dispatcher stopped is seen.
/// </summary>
public sealed class OutboxWatch(NpgsqlDataSource dataSource, OutboxMetrics metrics, TimeProvider time)
{
    private const string Query = """
        SELECT COALESCE((SELECT EXTRACT(EPOCH FROM now() - min(created_at)) FROM core.outbox_messages WHERE state = 'Pending'), 0)::double precision,
               (SELECT count(*) FROM core.outbox_messages WHERE state = 'DeadLettered')
        """;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var setup = new NpgsqlCommand(sql, connection, transaction);
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(Query, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        metrics.Counted(reader.GetDouble(0), reader.GetInt64(1), time.GetUtcNow());
    }
}

internal sealed partial class OutboxWatchService(OutboxWatch watch, ILogger<OutboxWatchService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await watch.RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogFailed(logger, ex.GetType().Name);
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }

    [LoggerMessage(EventId = 100, Level = LogLevel.Error, Message = "The outbox could not be looked at ({ErrorType}).")]
    private static partial void LogFailed(ILogger logger, string errorType);
}

public static class OutboxWatchExtensions
{
    /// <summary>The Worker's watch over the outbox. Needs <c>AddSynvroPersistence</c>.</summary>
    public static IServiceCollection AddOutboxWatch(this IServiceCollection services)
    {
        services.AddSingleton<OutboxMetrics>();
        services.AddSingleton(sp => new OutboxWatch(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<OutboxMetrics>(), TimeProvider.System));
        services.AddHostedService<OutboxWatchService>();
        return services;
    }
}
