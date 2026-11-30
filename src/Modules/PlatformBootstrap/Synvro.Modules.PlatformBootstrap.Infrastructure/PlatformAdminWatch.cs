using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

/// <summary>What the Worker reports about platform administrators, for <c>deploy/prometheus/platform-admin-alerts.yml</c>. No labels. A gauge is absent until known.</summary>
public sealed class PlatformAdminMetrics : IDisposable
{
    private readonly Meter _meter = new("Synvro.PlatformAdmins");
    private long? _changed;
    private long? _ranAt;

    public PlatformAdminMetrics()
    {
        Gauge("synvro.platform.admins.changed_recently", "Platform administrators created, or changed in role, status or user, in the last 7 days", () => _changed);
        Gauge("synvro.platform.admins.watch.last_success.timestamp.seconds", "When the changed platform administrators were last counted", () => _ranAt);
    }

    public void Counted(int changed, DateTimeOffset at)
    {
        lock (_meter)
        {
            _changed = changed;
            _ranAt = at.ToUnixTimeSeconds();
        }
    }

    private void Gauge(string name, string description, Func<long?> value) =>
        _meter.CreateObservableGauge(
            name,
            () =>
            {
                lock (_meter)
                {
                    return value() is { } known ? new[] { new Measurement<long>(known) } : [];
                }
            },
            unit: null,
            description);

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// FR-FND-009: counts the platform administrators changed lately. The times are the database's own, which the hosts' login cannot write, so one added past the application is counted too.
/// It reads as <c>synvro_platform</c> in a read only transaction it rolls back, and writes no audit record: nobody asked for it.
/// </summary>
public sealed class PlatformAdminWatch(NpgsqlDataSource dataSource, PlatformAdminMetrics metrics, TimeProvider time)
{
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var setup = new NpgsqlCommand(sql, connection, transaction);
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand("SELECT count(*) FROM platform.platform_admins WHERE change_recorded_at > now() - interval '7 days'", connection, transaction);
        var changed = checked((int)(long)(await command.ExecuteScalarAsync(cancellationToken))!);
        metrics.Counted(changed, time.GetUtcNow());
        return changed;
    }
}

internal sealed partial class PlatformAdminWatchService(PlatformAdminWatch watch, ILogger<PlatformAdminWatchService> logger) : BackgroundService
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

    [LoggerMessage(EventId = 95, Level = LogLevel.Error, Message = "The changed platform administrators could not be counted ({ErrorType}).")]
    private static partial void LogFailed(ILogger logger, string errorType);
}

public static class PlatformAdminWatchExtensions
{
    /// <summary>The Worker's watch over platform administrators. Needs <c>AddSynvroPersistence</c>.</summary>
    public static IServiceCollection AddPlatformAdminWatch(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<PlatformAdminMetrics>();
        services.AddSingleton(sp => new PlatformAdminWatch(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<PlatformAdminMetrics>(), TimeProvider.System));
        services.AddHostedService<PlatformAdminWatchService>();
        return services;
    }
}
