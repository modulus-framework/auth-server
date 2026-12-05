using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Synvro.BuildingBlocks.Infrastructure.Health;

/// <summary>
/// Readiness as a metric (FR-OPS-003), so that an alert can name the dependency that is down: 1 when up, 0 otherwise. A scrape cannot run the checks itself, so
/// <see cref="ReadinessReportService"/> runs them. Absent until the first run.
/// </summary>
public sealed class ReadinessMetrics : IDisposable
{
    private readonly Meter _meter = new("Synvro.Health");
    private volatile IReadOnlyList<ComponentHealth> _components = [];

    public ReadinessMetrics() => _meter.CreateObservableGauge(
        "synvro.readiness.status",
        () => _components.Select(c => new Measurement<long>(c.State == HealthState.Up ? 1 : 0, new KeyValuePair<string, object?>("component", c.Name))).ToArray(),
        unit: null,
        "Whether each dependency of readiness is up (1) or not (0), checked every 15 seconds");

    public void Report(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        _components = report.Components;
    }

    public void Dispose() => _meter.Dispose();
}

internal sealed class ReadinessReportService(HealthService health, ReadinessMetrics metrics) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // CheckReadinessAsync reports a failing or slow component instead of throwing.
            metrics.Report(await health.CheckReadinessAsync(stoppingToken));
            await Task.Delay(Interval, stoppingToken);
        }
    }
}

public static class ReadinessReportExtensions
{
    /// <summary>Runs the readiness checks on a timer and publishes the result. Needs <c>AddSynvroHealth</c>.</summary>
    public static IServiceCollection AddReadinessReport(this IServiceCollection services)
    {
        services.AddSingleton<ReadinessMetrics>();
        services.AddHostedService<ReadinessReportService>();
        return services;
    }
}
