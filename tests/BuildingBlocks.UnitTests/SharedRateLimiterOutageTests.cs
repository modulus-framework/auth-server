using Microsoft.Extensions.Logging.Abstractions;
using Synvro.BuildingBlocks.Web.RateLimiting;

namespace Synvro.BuildingBlocks.UnitTests;

/// <summary>
/// While the shared counters cannot be used, one instance counts by itself and allows half of each limit (ADR-009, spec 009 section 9). The pending places of a failure budget are part of that
/// limit: they bound how many attempts whose outcome is not known yet may pass the failure limits together. Left whole, each instance would admit all of them on its own, so the allowance of
/// the installation would grow with its instances during exactly the outage that removes the shared count.
/// </summary>
public sealed class SharedRateLimiterOutageTests
{
    private sealed class Unreachable : IRateCounterStore
    {
        public Task<RateDecision> TryAcquireAsync(string key, IReadOnlyList<RateRule> rules, CancellationToken cancellationToken) => throw new RateCounterUnavailableException("down");

        public Task<RateDecision> TryBeginAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, CancellationToken cancellationToken) => throw new RateCounterUnavailableException("down");

        public Task EndAttemptAsync(string attemptId, IReadOnlyList<FailureBudget> budgets, bool failed, CancellationToken cancellationToken) => throw new RateCounterUnavailableException("down");
    }

    private static FailureBudget Budget(int maxPending) => new("k", [new RateRule(1000, TimeSpan.FromMinutes(1))], maxPending);

    [Theory]
    [Trait("AS", "AB-09")]
    [InlineData(8, 4)]
    [InlineData(5, 2)]
    [InlineData(2, 1)]
    [InlineData(1, 1)]
    public async Task Without_the_shared_counters_an_instance_allows_half_of_the_pending_places(int configured, int expected)
    {
        var limiter = new SharedRateLimiter(new Unreachable(), TimeProvider.System, NullLogger<SharedRateLimiter>.Instance);
        var allowed = 0;
        var held = new List<RateAttempt>();

        for (var i = 0; i < configured + 2; i++)
        {
            var attempt = await limiter.BeginAttemptAsync([Budget(configured)], CancellationToken.None);
            held.Add(attempt);
            if (attempt.Allowed)
            {
                allowed++;
            }
        }

        Assert.Equal(expected, allowed);
    }

    [Fact]
    [Trait("AS", "AB-09")]
    public async Task A_place_is_given_back_when_the_attempt_ends_so_the_limit_is_not_used_up_for_good()
    {
        var limiter = new SharedRateLimiter(new Unreachable(), TimeProvider.System, NullLogger<SharedRateLimiter>.Instance);
        var budgets = new[] { Budget(4) };

        var first = await limiter.BeginAttemptAsync(budgets, CancellationToken.None);
        var second = await limiter.BeginAttemptAsync(budgets, CancellationToken.None);
        var refused = await limiter.BeginAttemptAsync(budgets, CancellationToken.None);
        Assert.True(first.Allowed && second.Allowed);
        Assert.False(refused.Allowed);

        await first.EndAsync(failed: false);
        var again = await limiter.BeginAttemptAsync(budgets, CancellationToken.None);
        Assert.True(again.Allowed);
    }
}
