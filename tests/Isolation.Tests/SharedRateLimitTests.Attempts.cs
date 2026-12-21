using Synvro.BuildingBlocks.Infrastructure;
using Synvro.BuildingBlocks.Web.RateLimiting;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Limits on failed attempts, such as wrong client secrets (security baseline, "Abuse limits"; owner decision 2026-11-27, spec 007 section 9): only failures count, a used-up limit refuses
/// every attempt, and attempts that arrive together are bounded.
/// </summary>
public sealed partial class SharedRateLimitTests
{
    private static FailureBudget Budget(string key, int maxPending = 50, params RateRule[] rules) => new(key, rules.Length > 0 ? rules : [TenAMinute, ThirtyInTen], maxPending);

    /// <summary>Runs attempts one after another and returns how many were let through.</summary>
    private static async Task<int> LetThroughAsync(SharedRateLimiter limiter, int attempts, bool failed, params FailureBudget[] budgets)
    {
        var through = 0;
        for (var i = 0; i < attempts; i++)
        {
            var attempt = await limiter.BeginAttemptAsync(budgets, default);
            through += attempt.Allowed ? 1 : 0;
            await attempt.EndAsync(failed);
        }

        return through;
    }

    [Fact]
    [Trait("AS", "AB-10")]
    public async Task Only_failures_count_and_two_instances_count_them_together()
    {
        var budget = Budget(Key());
        SharedRateLimiter first = Instance(), second = Instance();

        Assert.Equal(60, await LetThroughAsync(first, 60, failed: false, budget));
        Assert.Equal(10, await LetThroughAsync(first, 6, failed: true, budget) + await LetThroughAsync(second, 6, failed: true, budget));

        // The limit is used up: now an attempt that would have succeeded is refused too, or the limit would not stop guessing.
        var refused = await second.BeginAttemptAsync([budget], default);
        Assert.False(refused.Allowed);
        Assert.InRange(refused.RetryAfter, TimeSpan.FromMilliseconds(1), TimeSpan.FromMinutes(1));
        Assert.Equal(10, await LetThroughAsync(first, 12, failed: true, Budget(Key())));
    }

    [Fact]
    [Trait("AS", "AB-10")]
    public async Task One_full_budget_refuses_the_attempt_and_leaves_the_others_untouched()
    {
        var limiter = Instance();
        var address = Budget(Key(), 150, new RateRule(30, TimeSpan.FromMinutes(1)));
        var first = Budget(address.Key + ":first", 50, TenAMinute);
        var second = Budget(address.Key + ":second", 50, TenAMinute);

        Assert.Equal(10, await LetThroughAsync(limiter, 25, failed: true, first, address));
        // The first application stopped at its own limit; its neighbour at the same address still has all of its own.
        Assert.Equal(10, await LetThroughAsync(limiter, 25, failed: true, second, address));
        // Ten are left for the address, whatever client ids are named.
        var through = 0;
        for (var i = 0; i < 25; i++)
        {
            through += await LetThroughAsync(limiter, 1, failed: true, Budget($"{address.Key}:{i}", 50, TenAMinute), address);
        }

        Assert.Equal(10, through);
    }

    [Theory]
    [Trait("AS", "AB-10")]
    [InlineData(false)]
    [InlineData(true)] // without the shared counters
    public async Task Attempts_that_arrive_together_cannot_pass_more_than_the_pending_places(bool unavailable)
    {
        var budget = Budget(Key(), maxPending: 20);
        var instance = unavailable ? Instance(port: 1) : Instance();
        if (!unavailable)
        {
            // Connected before the burst: a connection that is still being made when 90 calls arrive can time out on a slow machine, and a call that times out falls back to this
            // instance's own places, which is designed behaviour but not what this test measures.
            await (await instance.BeginAttemptAsync([Budget(Key())], default)).EndAsync(failed: false);
        }

        var attempts = await Task.WhenAll(Enumerable.Range(0, 90).Select(_ => instance.BeginAttemptAsync([budget], default)));

        var through = attempts.Where(a => a.Allowed).ToList();
        // Without the shared counters an instance allows half of each limit, its pending places included (2026-12-21): left whole, every instance would admit all of them by itself.
        Assert.Equal(unavailable ? 10 : 20, through.Count);
        Assert.All(attempts.Where(a => !a.Allowed), a => Assert.InRange(a.RetryAfter, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1)));

        // The places come back when the attempts end, and ending one twice gives back and counts nothing more.
        foreach (var attempt in through)
        {
            await attempt.EndAsync(failed: false);
            await attempt.EndAsync(failed: true);
        }

        Assert.True((await instance.BeginAttemptAsync([budget], default)).Allowed);
    }

    [Fact]
    [Trait("AS", "AB-10")]
    public async Task Without_the_shared_counters_an_instance_allows_half_the_failures()
    {
        var limiter = Instance(port: 1);

        Assert.Equal(40, await LetThroughAsync(limiter, 40, failed: false, Budget(Key())));
        Assert.Equal(5, await LetThroughAsync(limiter, 40, failed: true, Budget(Key())));
        Assert.Equal(15, await LetThroughAsync(limiter, 40, failed: true, Budget(Key(), 50, ThirtyInTen)));
    }

    [Fact]
    public async Task A_pending_place_that_is_never_given_back_lapses()
    {
        var budget = Budget(Key(), maxPending: 1);
        var store = new ValkeyRateCounterStore(Settings(), pendingLease: TimeSpan.FromSeconds(1));

        Assert.True((await store.TryBeginAttemptAsync("lost", [budget], default)).Allowed);
        Assert.False((await store.TryBeginAttemptAsync("next", [budget], default)).Allowed);
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        Assert.True((await store.TryBeginAttemptAsync("next", [budget], default)).Allowed);
    }
}
