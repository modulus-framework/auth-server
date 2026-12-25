using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.Modules.KeyLifecycle.Application;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>What the Worker reports about key age, for the alert of FR-OPS-003. The label is the key's purpose: no organization, no key id. Gauges are absent until known.</summary>
public sealed class KeyAgeMetrics : IDisposable
{
    private readonly Meter _meter = new("Synvro.Keys");
    private readonly Counter<long> _failures;
    private (string Purpose, double Ratio)[] _ratios = [];
    private long? _ranAt;

    public KeyAgeMetrics()
    {
        _meter.CreateObservableGauge(
            "synvro.keys.active.age_ratio",
            () => _ratios.Select(r => new Measurement<double>(r.Ratio, new KeyValuePair<string, object?>("purpose", r.Purpose))).ToArray(),
            unit: null,
            "Age of the oldest Active key as a share of the rotation age; above 1 its rotation is overdue");
        _meter.CreateObservableGauge(
            "synvro.keys.watch.last_success.timestamp.seconds",
            () => _ranAt is { } at ? new[] { new Measurement<long>(at) } : [],
            unit: null,
            "When key ages were last read");
        _failures = _meter.CreateCounter<long>("synvro.keys.maintenance.failures.total", description: "Organizations whose key maintenance failed, counted once per run");
    }

    public void Read((string Purpose, double Ratio)[] ratios, DateTimeOffset at)
    {
        _ratios = ratios;
        _ranAt = at.ToUnixTimeSeconds();
    }

    public void MaintenanceFailed() => _failures.Add(1);

    public void Dispose() => _meter.Dispose();
}

/// <summary>Reads the oldest Active key of every organization as <c>synvro_platform</c> in a read only transaction it rolls back: ages only, no key material, no audit record.</summary>
public sealed class KeyAgeWatch(NpgsqlDataSource dataSource, KeyPolicy policy, KeyAgeMetrics metrics, TimeProvider time)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var setup = new NpgsqlCommand(sql, connection, transaction);
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand("SELECT CASE purpose WHEN 'signing_rsa' THEN 'signing' ELSE purpose END, min(created_at) FROM keys.key_versions WHERE state = 'Active' GROUP BY 1", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ratios = new List<(string, double)>();
        var now = time.GetUtcNow();
        while (await reader.ReadAsync(cancellationToken))
        {
            ratios.Add((reader.GetString(0), (now - reader.GetFieldValue<DateTimeOffset>(1)) / policy.RotationAge));
        }

        metrics.Read([.. ratios], now);
    }
}

internal sealed partial class KeyAgeWatchService(KeyAgeWatch watch, ILogger<KeyAgeWatchService> logger) : BackgroundService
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

    [LoggerMessage(EventId = 101, Level = LogLevel.Error, Message = "Key ages could not be read ({ErrorType}).")]
    private static partial void LogFailed(ILogger logger, string errorType);
}
