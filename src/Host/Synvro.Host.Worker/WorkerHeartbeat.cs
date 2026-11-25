using Synvro.BuildingBlocks.Infrastructure.Health;

namespace Synvro.Host.Worker;

/// <summary>
/// Placeholder worker loop: logs readiness of its dependencies once a minute so a running worker is observable.
/// Jobs (outbox dispatcher, key rotation, retention, rollups) are added by their modules.
/// </summary>
internal sealed partial class WorkerHeartbeat(HealthService health, ILogger<WorkerHeartbeat> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            var report = await health.CheckReadinessAsync(stoppingToken);
            var components = string.Join(",", report.Components.Select(c => $"{c.Name}={c.State}"));
            LogReadiness(logger, report.Status, components);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Worker readiness {Status}: {Components}")]
    private static partial void LogReadiness(ILogger logger, HealthState status, string components);
}
