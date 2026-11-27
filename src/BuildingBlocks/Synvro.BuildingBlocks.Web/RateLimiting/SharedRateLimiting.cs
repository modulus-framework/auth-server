using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Synvro.BuildingBlocks.Web.RateLimiting;

/// <summary>At most <paramref name="Permits"/> in each window of this length.</summary>
public sealed record RateRule(int Permits, TimeSpan Window);

public readonly record struct RateDecision(bool Allowed, TimeSpan RetryAfter);

/// <summary>The counters cannot be reached, so they say nothing about a request.</summary>
public sealed class RateCounterUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface IRateCounterStore
{
    /// <summary>
    /// Counts one request against every rule of <paramref name="key"/>, or against none when any of them is used up, as one step. A refused request is not counted, so it does not push the
    /// end of a window further away. Throws <see cref="RateCounterUnavailableException"/> when it cannot count.
    /// </summary>
    Task<RateDecision> TryAcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken);
}

/// <summary>Counters in this process only: what an instance falls back to, and what tests use.</summary>
public sealed class InMemoryRateCounterStore(TimeProvider time) : IRateCounterStore
{
    private const int SweepEvery = 1024;

    private readonly Dictionary<(string Key, TimeSpan Window), (int Count, DateTimeOffset Ends)> _counters = [];
    private readonly Lock _lock = new();
    private int _calls;

    public Task<RateDecision> TryAcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (++_calls % SweepEvery == 0)
            {
                foreach (var ended in _counters.Where(c => c.Value.Ends <= now).Select(c => c.Key).ToList())
                {
                    _counters.Remove(ended);
                }
            }

            var wait = TimeSpan.Zero;
            foreach (var rule in rules)
            {
                if (_counters.TryGetValue((key, rule.Window), out var counter) && counter.Ends > now && counter.Count >= rule.Permits && counter.Ends - now > wait)
                {
                    wait = counter.Ends - now;
                }
            }

            if (wait > TimeSpan.Zero)
            {
                return Task.FromResult(new RateDecision(false, wait));
            }

            foreach (var rule in rules)
            {
                _counters[(key, rule.Window)] = _counters.TryGetValue((key, rule.Window), out var counter) && counter.Ends > now ? (counter.Count + 1, counter.Ends) : (1, now + rule.Window);
            }

            return Task.FromResult(new RateDecision(true, TimeSpan.Zero));
        }
    }
}

/// <summary>
/// The limit of ADR-009: counted in the shared store, so that adding instances adds no allowance. While that store cannot be used, this instance counts by itself and allows half of each
/// limit (owner decision 2026-11-27, spec 009 section 9). It never lets a request through uncounted.
/// </summary>
public sealed partial class SharedRateLimiter(IRateCounterStore shared, TimeProvider time, ILogger<SharedRateLimiter> logger)
{
    private static readonly Meter Meter = new("Synvro.RateLimit");
    private static readonly Counter<long> Fallbacks = Meter.CreateCounter<long>("synvro.rate_limit.fallback.total", description: "Requests counted by one instance alone because the shared counters could not be used");

    private readonly InMemoryRateCounterStore _own = new(time);
    private int _degraded;

    public async Task<RateDecision> AcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        try
        {
            var decision = await shared.TryAcquireAsync(key, rules, cancellationToken);
            if (Interlocked.Exchange(ref _degraded, 0) == 1)
            {
                LogRestored(logger);
            }

            return decision;
        }
        catch (RateCounterUnavailableException ex)
        {
            // Said once, not for every request of an outage.
            if (Interlocked.Exchange(ref _degraded, 1) == 0)
            {
                LogDegraded(logger, ex.InnerException?.GetType().Name ?? ex.GetType().Name);
            }

            Fallbacks.Add(1);
            return await _own.TryAcquireAsync(key, [.. rules.Select(r => r with { Permits = Math.Max(1, r.Permits / 2) })], cancellationToken);
        }
    }

    [LoggerMessage(EventId = 80, Level = LogLevel.Error, Message = "The shared rate limit counters cannot be used ({ErrorType}): this instance counts by itself and allows half of each limit")]
    private static partial void LogDegraded(ILogger logger, string errorType);

    [LoggerMessage(EventId = 81, Level = LogLevel.Information, Message = "The shared rate limit counters are in use again")]
    private static partial void LogRestored(ILogger logger);
}

/// <summary>Puts <see cref="SharedRateLimiter"/> behind ASP.NET Core's rate limiting middleware, which asks without waiting first and then asynchronously: the answer comes from the second.</summary>
public sealed class SharedWindowRateLimiter(SharedRateLimiter limiter, string key, IReadOnlyList<RateRule> rules) : RateLimiter
{
    private long _used = Stopwatch.GetTimestamp();

    // The counts are not held here, so an unused limiter can be dropped at any time.
    public override TimeSpan? IdleDuration => Stopwatch.GetElapsedTime(Interlocked.Read(ref _used));

    public override RateLimiterStatistics? GetStatistics() => null;

    protected override RateLimitLease AttemptAcquireCore(int permitCount) => new Lease(false, null);

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _used, Stopwatch.GetTimestamp());
        var decision = await limiter.AcquireAsync(key, rules, cancellationToken);
        return new Lease(decision.Allowed, decision.Allowed ? null : decision.RetryAfter);
    }

    private sealed class Lease(bool acquired, TimeSpan? retryAfter) : RateLimitLease
    {
        public override bool IsAcquired => acquired;

        public override IEnumerable<string> MetadataNames => retryAfter is null ? [] : [MetadataName.RetryAfter.Name];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = retryAfter is not null && metadataName == MetadataName.RetryAfter.Name ? retryAfter.Value : null;
            return metadata is not null;
        }
    }
}

public static class SharedRateLimitingExtensions
{
    /// <summary>Registers <see cref="SharedRateLimiter"/>. The host must also register an <see cref="IRateCounterStore"/>: there is deliberately no default.</summary>
    public static IServiceCollection AddSharedRateLimiting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SharedRateLimiter>();
        return services;
    }

    /// <summary>The partition of one policy for one organization and client address. Keys begin <c>r:{organizationId}:</c> (ADR-009).</summary>
    public static RateLimitPartition<string> SharedPartition(this IServiceProvider services, string policy, string organization, string address, params RateRule[] rules)
    {
        var limiter = services.GetRequiredService<SharedRateLimiter>();
        return RateLimitPartition.Get($"r:{organization}:rl:{policy}:{address}", key => new SharedWindowRateLimiter(limiter, key, rules));
    }
}
