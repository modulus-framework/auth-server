using System.Reflection;
using Microsoft.Extensions.Options;

namespace Synvro.BuildingBlocks.Infrastructure.Health;

/// <summary>Runs every registered component in parallel, each under a time limit, and aggregates the result.</summary>
public sealed class HealthService(IEnumerable<IHealthComponent> components, IOptions<HealthOptions> options)
{
    private static readonly string Version =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";

    public async Task<HealthReport> CheckReadinessAsync(CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(components.Select(c => RunAsync(c, cancellationToken)));
        var status = results.Any(r => r.State == HealthState.Down)
            ? HealthState.Down
            : results.Any(r => r.State == HealthState.Degraded) ? HealthState.Degraded : HealthState.Up;
        return new HealthReport(status, results, Version, DateTimeOffset.UtcNow);
    }

    private async Task<ComponentHealth> RunAsync(IHealthComponent component, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Value.ComponentTimeout);
        try
        {
            var task = component.CheckAsync(timeout.Token);
            var finished = await Task.WhenAny(task, Task.Delay(options.Value.ComponentTimeout, cancellationToken));
            if (finished != task)
            {
                await timeout.CancelAsync();
                return new ComponentHealth(component.Name, HealthState.Down, null, "timeout");
            }

            return await task;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ComponentHealth(component.Name, HealthState.Down, null, "timeout");
        }
#pragma warning disable CA1031 // A failing probe must never break the readiness endpoint.
        catch (Exception)
#pragma warning restore CA1031
        {
            return new ComponentHealth(component.Name, HealthState.Down, null, "error");
        }
    }
}
