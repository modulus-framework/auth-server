using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Web.RateLimiting;

namespace Synvro.BuildingBlocks.Infrastructure;

/// <summary>
/// Rate limit counters in Valkey (ADR-009), one key per rule: <c>{key}:{window in ms}</c>, which expires with its window. A script reads and counts all rules as one step, so requests
/// that arrive together cannot all see room. Anything that keeps it from counting is <see cref="RateCounterUnavailableException"/>, within a short time: a login must not wait for a
/// Valkey that does not answer. The script touches several keys of one request, so this needs a single Valkey (or one primary), not a cluster.
/// </summary>
public sealed class ValkeyRateCounterStore : IRateCounterStore, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(500);

    // ARGV: for each key its permits and its window in ms. Returns -1 when counted, else the ms until every used-up rule has room again; then nothing is counted.
    private const string Script =
        """
        local wait = -1
        for i, key in ipairs(KEYS) do
          if tonumber(redis.call('GET', key) or '0') >= tonumber(ARGV[2 * i - 1]) then
            local left = redis.call('PTTL', key)
            if left < 0 then
              left = tonumber(ARGV[2 * i])
              redis.call('PEXPIRE', key, left)
            end
            if left > wait then wait = left end
          end
        end
        if wait >= 0 then return wait end
        for i, key in ipairs(KEYS) do
          if redis.call('INCR', key) == 1 then redis.call('PEXPIRE', key, ARGV[2 * i]) end
        end
        return -1
        """;

    // Attempts. Per budget the keys are its pending places (a sorted set, scored by when each lapses) and one counter per rule. ARGV: attempt id, lease in ms, then per budget its
    // pending places allowed, its number of rules, and per rule permits and window in ms. Answers as Script does; nothing is taken when refused.
    private const string BeginScript =
        """
        local time = redis.call('TIME')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        local lease = tonumber(ARGV[2])
        local wait = -1
        local pending = {}
        local k, a = 1, 3
        while a <= #ARGV do
          local places = KEYS[k]
          local allowed, rules = tonumber(ARGV[a]), tonumber(ARGV[a + 1])
          k, a = k + 1, a + 2
          redis.call('ZREMRANGEBYSCORE', places, '-inf', now)
          if redis.call('ZCARD', places) >= allowed and wait < 1000 then wait = 1000 end
          for _ = 1, rules do
            if tonumber(redis.call('GET', KEYS[k]) or '0') >= tonumber(ARGV[a]) then
              local left = redis.call('PTTL', KEYS[k])
              if left < 0 then
                left = tonumber(ARGV[a + 1])
                redis.call('PEXPIRE', KEYS[k], left)
              end
              if left > wait then wait = left end
            end
            k, a = k + 1, a + 2
          end
          pending[#pending + 1] = places
        end
        if wait >= 0 then return wait end
        for _, places in ipairs(pending) do
          redis.call('ZADD', places, now + lease, ARGV[1])
          redis.call('PEXPIRE', places, lease)
        end
        return -1
        """;

    // Same keys. ARGV: attempt id, 1 when it failed, then per budget as above.
    private const string EndScript =
        """
        local k, a = 1, 3
        while a <= #ARGV do
          redis.call('ZREM', KEYS[k], ARGV[1])
          local rules = tonumber(ARGV[a + 1])
          k, a = k + 1, a + 2
          for _ = 1, rules do
            if ARGV[2] == '1' and redis.call('INCR', KEYS[k]) == 1 then redis.call('PEXPIRE', KEYS[k], ARGV[a + 1]) end
            k, a = k + 1, a + 2
          end
        end
        return -1
        """;

    private readonly ConfigurationOptions _options;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private ConnectionMultiplexer? _connection;

    private readonly TimeSpan _pendingLease;

    /// <param name="pendingLease">How long a pending place of an attempt is kept when it is never given back (default 30 seconds).</param>
    public ValkeyRateCounterStore(ValkeySettings settings, TimeSpan? pendingLease = null)
    {
        _pendingLease = pendingLease ?? TimeSpan.FromSeconds(30);
        ArgumentNullException.ThrowIfNull(settings);
        _options = new ConfigurationOptions
        {
            Password = settings.Password,
            AbortOnConnectFail = false, // keeps trying in the background, so that the shared counters come back by themselves
            ConnectRetry = 1,
            ConnectTimeout = 1000,
            SyncTimeout = (int)Timeout.TotalMilliseconds,
            AsyncTimeout = (int)Timeout.TotalMilliseconds,
            BacklogPolicy = BacklogPolicy.FailFast, // while disconnected a command fails at once instead of waiting in a queue
            ClientName = "synvro",
        };
        _options.EndPoints.Add(settings.Host, settings.Port);
    }

    public async Task<RateDecision> TryAcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var keys = new List<RedisKey>(rules.Count);
        var values = new List<RedisValue>(rules.Count * 2);
        Add(keys, values, key, rules);
        return await RunAsync(Script, keys, values, cancellationToken);
    }

    public Task<RateDecision> TryBeginAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, CancellationToken cancellationToken) =>
        RunAttemptAsync(BeginScript, [attemptId, (long)_pendingLease.TotalMilliseconds], budgets, cancellationToken);

    public Task EndAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, bool failed, CancellationToken cancellationToken) =>
        RunAttemptAsync(EndScript, [attemptId, failed ? 1 : 0], budgets, cancellationToken);

    private Task<RateDecision> RunAttemptAsync(string script, List<RedisValue> values, IReadOnlyList<FailureBudget> budgets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budgets);
        var keys = new List<RedisKey>();
        foreach (var budget in budgets)
        {
            keys.Add($"{budget.Key}:pending");
            values.Add(budget.MaxPending);
            values.Add(budget.Failures.Count);
            Add(keys, values, budget.Key, budget.Failures);
        }

        return RunAsync(script, keys, values, cancellationToken);
    }

    private static void Add(List<RedisKey> keys, List<RedisValue> values, string key, IReadOnlyList<RateRule> rules)
    {
        foreach (var rule in rules)
        {
            var window = (long)rule.Window.TotalMilliseconds;
            keys.Add($"{key}:{window.ToString(CultureInfo.InvariantCulture)}");
            values.Add(rule.Permits);
            values.Add(window);
        }
    }

    private async Task<RateDecision> RunAsync(string script, List<RedisKey> keys, List<RedisValue> values, CancellationToken cancellationToken)
    {
        try
        {
            var connection = await ConnectionAsync(cancellationToken);
            var wait = (long)await connection.GetDatabase().ScriptEvaluateAsync(script, [.. keys], [.. values]).WaitAsync(cancellationToken);
            return wait < 0 ? new RateDecision(true, TimeSpan.Zero) : new RateDecision(false, TimeSpan.FromMilliseconds(Math.Max(1, wait)));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or ObjectDisposedException)
        {
            throw new RateCounterUnavailableException("Valkey could not count the request.", ex);
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connecting.Dispose();
    }

    private async Task<ConnectionMultiplexer> ConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is { } ready)
        {
            return ready;
        }

        await _connecting.WaitAsync(cancellationToken);
        try
        {
            return _connection ??= await ConnectionMultiplexer.ConnectAsync(_options);
        }
        finally
        {
            _connecting.Release();
        }
    }
}

public static class ValkeyRateCounterExtensions
{
    /// <summary>The shared rate limit counters in Valkey (ADR-009). Needs the validated <c>Valkey</c> settings of <c>AddSynvroPlatformDependencies</c>.</summary>
    public static IServiceCollection AddValkeyRateCounters(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IRateCounterStore>(sp => new ValkeyRateCounterStore(sp.GetRequiredService<IOptions<ValkeySettings>>().Value));
        return services;
    }
}
