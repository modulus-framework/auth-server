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

    private readonly ConfigurationOptions _options;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private ConnectionMultiplexer? _connection;

    public ValkeyRateCounterStore(ValkeySettings settings)
    {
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
        var keys = new RedisKey[rules.Count];
        var values = new RedisValue[rules.Count * 2];
        for (var i = 0; i < rules.Count; i++)
        {
            var window = (long)rules[i].Window.TotalMilliseconds;
            keys[i] = $"{key}:{window.ToString(CultureInfo.InvariantCulture)}";
            values[2 * i] = rules[i].Permits;
            values[(2 * i) + 1] = window;
        }

        try
        {
            var connection = await ConnectionAsync(cancellationToken);
            var wait = (long)await connection.GetDatabase().ScriptEvaluateAsync(Script, keys, values).WaitAsync(cancellationToken);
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
