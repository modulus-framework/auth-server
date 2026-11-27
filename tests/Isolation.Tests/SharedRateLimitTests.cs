using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Synvro.BuildingBlocks.Infrastructure;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Web.RateLimiting;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The rate limit shared between instances (ADR-009, gap G-18; owner decision 2026-11-27, spec 009 section 9): counted in Valkey, and while Valkey cannot be used each instance counts by
/// itself and allows half. Against a real Valkey of the test's own.
/// </summary>
[Trait("Category", "Isolation")]
public sealed partial class SharedRateLimitTests(SharedRateLimitTests.Valkey valkey) : IClassFixture<SharedRateLimitTests.Valkey>
{
    private const string Password = "valkey-test-pw";

    public sealed class Valkey : IAsyncLifetime
    {
        private Func<Task> _remove = null!;

        public int Port { get; private set; }

        /// <summary>Runs <c>pause</c> or <c>unpause</c> on the server: paused, it keeps its connections open and answers nothing.</summary>
        public Func<string, Task> Control { get; private set; } = null!;

        public async Task InitializeAsync() => (Port, _remove, Control) = await PostgresFixture.StartValkeyAsync(Password);

        public Task DisposeAsync() => _remove();
    }

    private ValkeySettings Settings(int? port = null, string password = Password) => new() { Host = "127.0.0.1", Port = port ?? valkey.Port, Password = password };

    private SharedRateLimiter Instance(int? port = null, string password = Password) => new(new ValkeyRateCounterStore(Settings(port, password)), TimeProvider.System, NullLogger<SharedRateLimiter>.Instance);

    private static string Key() => $"r:{Guid.CreateVersion7()}:rl:test:203.0.113.9";

    private static async Task<int> AllowedAsync(SharedRateLimiter limiter, string key, int attempts, params RateRule[] rules)
    {
        var allowed = 0;
        for (var i = 0; i < attempts; i++)
        {
            allowed += (await limiter.AcquireAsync(key, rules, default)).Allowed ? 1 : 0;
        }

        return allowed;
    }

    private static readonly RateRule TenAMinute = new(10, TimeSpan.FromMinutes(1));
    private static readonly RateRule ThirtyInTen = new(30, TimeSpan.FromMinutes(10));

    [Fact]
    [Trait("AS", "AB-09")]
    public async Task Two_instances_share_one_allowance()
    {
        var key = Key();
        SharedRateLimiter first = Instance(), second = Instance();

        var allowed = await AllowedAsync(first, key, 6, TenAMinute, ThirtyInTen) + await AllowedAsync(second, key, 6, TenAMinute, ThirtyInTen);

        Assert.Equal(10, allowed);
        Assert.False((await first.AcquireAsync(key, [TenAMinute, ThirtyInTen], default)).Allowed);
        Assert.True((await first.AcquireAsync(Key(), [TenAMinute, ThirtyInTen], default)).Allowed); // another key has its own
    }

    [Fact]
    [Trait("AS", "AB-09")]
    public async Task Requests_that_arrive_together_never_exceed_the_limit()
    {
        var key = Key();
        var instances = Enumerable.Range(0, 3).Select(_ => Instance()).ToList();
        await instances[0].AcquireAsync(Key(), [TenAMinute], default); // connected before the race

        var answers = await Task.WhenAll(Enumerable.Range(0, 90).Select(i => instances[i % 3].AcquireAsync(key, [TenAMinute, ThirtyInTen], default)));

        Assert.Equal(10, answers.Count(a => a.Allowed));
    }

    [Fact]
    [Trait("AS", "AB-09")]
    public async Task Both_limits_hold_and_a_refused_request_is_not_counted()
    {
        var key = Key();
        var limiter = Instance();
        RateRule shortRule = new(3, TimeSpan.FromSeconds(2)), longRule = new(5, TimeSpan.FromHours(1));

        Assert.Equal(3, await AllowedAsync(limiter, key, 8, shortRule, longRule));
        var burst = await limiter.AcquireAsync(key, [shortRule, longRule], default);
        Assert.InRange(burst.RetryAfter, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(2));

        await Task.Delay(TimeSpan.FromSeconds(2.2));

        // The five refused above cost nothing: two are left of the hour.
        Assert.Equal(2, await AllowedAsync(limiter, key, 6, shortRule, longRule));
        var long_ = await limiter.AcquireAsync(key, [shortRule, longRule], default);
        Assert.InRange(long_.RetryAfter, TimeSpan.FromMinutes(59), TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task Counters_are_kept_under_the_organization_and_expire()
    {
        var key = Key();
        await Instance().AcquireAsync(key, [TenAMinute, ThirtyInTen], default);

        await using var client = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{valkey.Port},password={Password}");
        var stored = client.GetServers()[0].Keys(pattern: key + ":*").Select(k => k.ToString()).Order(StringComparer.Ordinal).ToList();

        Assert.Equal([key + ":60000", key + ":600000"], stored);
        foreach (var name in stored)
        {
            var left = await client.GetDatabase().KeyTimeToLiveAsync(name);
            Assert.NotNull(left);
            Assert.InRange(left!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10));
        }
    }

    [Theory]
    [Trait("AS", "AB-09")]
    [InlineData(false)] // nothing listens
    [InlineData(true)] // Valkey refuses the password
    public async Task Without_the_shared_counters_an_instance_allows_half_and_answers_quickly(bool wrongPassword)
    {
        var limiter = wrongPassword ? Instance(password: "not-the-password") : Instance(port: 1);
        var key = Key();
        var started = Stopwatch.GetTimestamp();

        Assert.Equal(5, await AllowedAsync(limiter, key, 40, TenAMinute, ThirtyInTen));

        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10), $"took {Stopwatch.GetElapsedTime(started)}");
        // Half of 30 over ten minutes too, and never less than one.
        Assert.Equal(15, await AllowedAsync(limiter, Key(), 40, ThirtyInTen));
        Assert.Equal(1, await AllowedAsync(limiter, Key(), 5, new RateRule(1, TimeSpan.FromMinutes(1))));
    }

    [Fact]
    [Trait("AS", "AB-09")]
    public async Task A_valkey_that_stops_answering_halves_the_limit_quickly_and_is_used_again_when_it_returns()
    {
        SharedRateLimiter limiter = Instance(), other = Instance();
        Assert.True((await limiter.AcquireAsync(Key(), [TenAMinute], default)).Allowed);

        await valkey.Control("pause");
        try
        {
            var started = Stopwatch.GetTimestamp();
            Assert.True((await limiter.AcquireAsync(Key(), [TenAMinute], default)).Allowed);
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3), $"one request waited {Stopwatch.GetElapsedTime(started)}");
            Assert.Equal(5, await AllowedAsync(limiter, Key(), 8, TenAMinute));
        }
        finally
        {
            await valkey.Control("unpause");
        }

        // Shared again: two instances together get one full allowance.
        var deadline = Stopwatch.GetTimestamp();
        int allowed;
        do
        {
            await Task.Delay(500);
            var key = Key();
            allowed = await AllowedAsync(limiter, key, 8, TenAMinute) + await AllowedAsync(other, key, 8, TenAMinute);
        }
        while (allowed != 10 && Stopwatch.GetElapsedTime(deadline) < TimeSpan.FromSeconds(30));

        Assert.Equal(10, allowed);
    }
}
