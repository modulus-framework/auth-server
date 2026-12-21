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

/// <summary>
/// What one key may fail: at most this many failures in each window, and at most <paramref name="MaxPending"/> attempts whose outcome is not known yet, which bounds how far attempts that
/// arrive together can pass the failure limits.
/// </summary>
public sealed record FailureBudget(string Key, IReadOnlyList<RateRule> Failures, int MaxPending);

/// <summary>The counters cannot be reached, so they say nothing about a request.</summary>
public sealed class RateCounterUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface IRateCounterStore
{
    /// <summary>
    /// Counts one request against every rule of <paramref name="key"/>, or against none when any of them is used up, as one step. A refused request is not counted, so it does not push the
    /// end of a window further away. Throws <see cref="RateCounterUnavailableException"/> when it cannot count.
    /// </summary>
    Task<RateDecision> TryAcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken);

    /// <summary>
    /// Takes a pending place for <paramref name="attemptId"/> in every budget, or in none when any of them has used up a failure limit or has no pending place left, as one step. A place
    /// that is never given back lapses by itself.
    /// </summary>
    Task<RateDecision> TryBeginAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, CancellationToken cancellationToken);

    /// <summary>Gives the places back and, when the attempt <paramref name="failed"/>, counts it against every failure limit of every budget.</summary>
    Task EndAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, bool failed, CancellationToken cancellationToken);
}

/// <summary>Counters in this process only: what an instance falls back to, and what tests use.</summary>
public sealed class InMemoryRateCounterStore(TimeProvider time) : IRateCounterStore
{
    private const int SweepEvery = 1024;
    private static readonly TimeSpan PendingLease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PendingRetry = TimeSpan.FromSeconds(1);

    private readonly Dictionary<(string Key, TimeSpan Window), (int Count, DateTimeOffset Ends)> _counters = [];
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _pending = [];
    private readonly Lock _lock = new();
    private int _calls;

    public Task<RateDecision> TryAcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var now = time.GetUtcNow();
        lock (_lock)
        {
            Sweep(now);
            var wait = Wait(key, rules, now);
            if (wait > TimeSpan.Zero)
            {
                return Task.FromResult(new RateDecision(false, wait));
            }

            Count(key, rules, now);
            return Task.FromResult(new RateDecision(true, TimeSpan.Zero));
        }
    }

    public Task<RateDecision> TryBeginAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budgets);
        var now = time.GetUtcNow();
        lock (_lock)
        {
            Sweep(now);
            var wait = TimeSpan.Zero;
            foreach (var budget in budgets)
            {
                var used = Wait(budget.Key, budget.Failures, now);
                if (_pending.TryGetValue(budget.Key, out var places))
                {
                    foreach (var lapsed in places.Where(p => p.Value <= now).Select(p => p.Key).ToList())
                    {
                        places.Remove(lapsed);
                    }

                    if (places.Count >= budget.MaxPending && used < PendingRetry)
                    {
                        used = PendingRetry;
                    }
                }

                wait = used > wait ? used : wait;
            }

            if (wait > TimeSpan.Zero)
            {
                return Task.FromResult(new RateDecision(false, wait));
            }

            foreach (var budget in budgets)
            {
                if (!_pending.TryGetValue(budget.Key, out var places))
                {
                    _pending[budget.Key] = places = [];
                }

                places[attemptId] = now + PendingLease;
            }

            return Task.FromResult(new RateDecision(true, TimeSpan.Zero));
        }
    }

    public Task EndAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, bool failed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budgets);
        var now = time.GetUtcNow();
        lock (_lock)
        {
            foreach (var budget in budgets)
            {
                if (_pending.TryGetValue(budget.Key, out var places) && places.Remove(attemptId) && places.Count == 0)
                {
                    _pending.Remove(budget.Key);
                }

                if (failed)
                {
                    Count(budget.Key, budget.Failures, now);
                }
            }
        }

        return Task.CompletedTask;
    }

    private TimeSpan Wait(string key, IReadOnlyList<RateRule> rules, DateTimeOffset now)
    {
        var wait = TimeSpan.Zero;
        foreach (var rule in rules)
        {
            if (_counters.TryGetValue((key, rule.Window), out var counter) && counter.Ends > now && counter.Count >= rule.Permits && counter.Ends - now > wait)
            {
                wait = counter.Ends - now;
            }
        }

        return wait;
    }

    private void Count(string key, IReadOnlyList<RateRule> rules, DateTimeOffset now)
    {
        foreach (var rule in rules)
        {
            _counters[(key, rule.Window)] = _counters.TryGetValue((key, rule.Window), out var counter) && counter.Ends > now ? (counter.Count + 1, counter.Ends) : (1, now + rule.Window);
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        if (++_calls % SweepEvery != 0)
        {
            return;
        }

        foreach (var ended in _counters.Where(c => c.Value.Ends <= now).Select(c => c.Key).ToList())
        {
            _counters.Remove(ended);
        }

        foreach (var idle in _pending.Where(p => p.Value.Values.All(lapses => lapses <= now)).Select(p => p.Key).ToList())
        {
            _pending.Remove(idle);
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

    internal static void PublishZero() => Fallbacks.Add(0);

    private readonly InMemoryRateCounterStore _own = new(time);
    private int _degraded;

    public async Task<RateDecision> AcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        try
        {
            var decision = await shared.TryAcquireAsync(key, rules, cancellationToken);
            Restored();
            return decision;
        }
        catch (RateCounterUnavailableException ex)
        {
            FellBack(ex);
            return await _own.TryAcquireAsync(key, Half(rules), cancellationToken);
        }
    }

    /// <summary>
    /// Asks before something that may fail, such as checking a secret. The caller must end an allowed attempt with its outcome. Successful attempts cost nothing. Falls back like
    /// <see cref="AcquireAsync"/>: this instance alone, with half of each failure limit.
    /// </summary>
    public async Task<RateAttempt> BeginAttemptAsync(IReadOnlyList<FailureBudget> budgets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budgets);
        var id = Guid.NewGuid().ToString("N");
        try
        {
            var decision = await shared.TryBeginAttemptAsync(id, budgets, cancellationToken);
            Restored();
            return new RateAttempt(decision, failed => EndSharedAsync(id, budgets, failed));
        }
        catch (RateCounterUnavailableException ex)
        {
            FellBack(ex);
            var own = Half(budgets);
            var decision = await _own.TryBeginAttemptAsync(id, own, cancellationToken);
            return new RateAttempt(decision, failed => _own.EndAttemptAsync(id, own, failed, CancellationToken.None));
        }
    }

    /// <summary>An outcome the shared counters cannot take is still counted, by this instance.</summary>
    private async Task EndSharedAsync(string id, IReadOnlyList<FailureBudget> budgets, bool failed)
    {
        try
        {
            await shared.EndAttemptAsync(id, budgets, failed, CancellationToken.None);
        }
        catch (RateCounterUnavailableException ex)
        {
            FellBack(ex);
            await _own.EndAttemptAsync(id, Half(budgets), failed, CancellationToken.None);
        }
    }

    private static List<RateRule> Half(IReadOnlyList<RateRule> rules) => [.. rules.Select(r => r with { Permits = Math.Max(1, r.Permits / 2) })];

    private static List<FailureBudget> Half(IReadOnlyList<FailureBudget> budgets) => [.. budgets.Select(b => b with { Failures = Half(b.Failures), MaxPending = Math.Max(1, b.MaxPending / 2) })];

    private void FellBack(RateCounterUnavailableException ex)
    {
        // Said once, not for every request of an outage.
        if (Interlocked.Exchange(ref _degraded, 1) == 0)
        {
            LogDegraded(logger, ex.InnerException?.GetType().Name ?? ex.GetType().Name);
        }

        Fallbacks.Add(1);
    }

    private void Restored()
    {
        if (Interlocked.Exchange(ref _degraded, 0) == 1)
        {
            LogRestored(logger);
        }
    }

    [LoggerMessage(EventId = 80, Level = LogLevel.Error, Message = "The shared rate limit counters cannot be used ({ErrorType}): this instance counts by itself and allows half of each limit")]
    private static partial void LogDegraded(ILogger logger, string errorType);

    [LoggerMessage(EventId = 81, Level = LogLevel.Information, Message = "The shared rate limit counters are in use again")]
    private static partial void LogRestored(ILogger logger);
}

/// <summary>An attempt asked for with <see cref="SharedRateLimiter.BeginAttemptAsync"/>.</summary>
public sealed class RateAttempt(RateDecision decision, Func<bool, Task> end)
{
    private int _ended;

    public bool Allowed => decision.Allowed;

    public TimeSpan RetryAfter => decision.RetryAfter;

    /// <summary>Records the outcome, once; later calls do nothing. Not cancellable: a caller that goes away must not escape the count.</summary>
    public Task EndAsync(bool failed) => Interlocked.Exchange(ref _ended, 1) == 0 && Allowed ? end(failed) : Task.CompletedTask;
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
        // Registered once however often this is called: the first registration of the limiter brings the zero of its counter.
        if (!services.Any(d => d.ServiceType == typeof(SharedRateLimiter)))
        {
            services.AddSingleton<SharedRateLimiter>();
            services.AddZeroAtStart(SharedRateLimiter.PublishZero);
        }

        return services;
    }

    /// <summary>The partition of one policy for one organization and client address. Keys begin <c>r:{organizationId}:</c> (ADR-009).</summary>
    public static RateLimitPartition<string> SharedPartition(this IServiceProvider services, string policy, string organization, string address, params RateRule[] rules)
    {
        var limiter = services.GetRequiredService<SharedRateLimiter>();
        return RateLimitPartition.Get($"r:{organization}:rl:{policy}:{address}", key => new SharedWindowRateLimiter(limiter, key, rules));
    }
}
