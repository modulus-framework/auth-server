using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Synvro.BuildingBlocks.Web.RateLimiting;

/// <summary>
/// Reports a counter as zero once the host has started, when whatever collects the metrics is listening. An alert on how much a counter rose sees nothing when the series first appears
/// already raised, and cannot tell "nothing happened" from "nothing is scraped" while there is no series.
/// </summary>
public static class ZeroAtStart
{
    public static IServiceCollection AddZeroAtStart(this IServiceCollection services, Action publish)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(publish);
        return services.AddSingleton<IHostedService>(new Publisher(publish));
    }

    // StartedAsync, not StartAsync: hosted services can start before the request pipeline, and so the metrics listener, exists.
    private sealed class Publisher(Action publish) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken)
        {
            publish();
            return Task.CompletedTask;
        }

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
