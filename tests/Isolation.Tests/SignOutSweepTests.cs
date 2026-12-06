using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Protocol.Infrastructure;
using Synvro.Modules.Sessions.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The sweep after "sign out everyone" (FR-SES-013, AS-SES-28 to AS-SES-31): the request sets the gate, the Worker finishes the token families, once, for every organization still pending.</summary>
[Collection("postgres")]
public sealed class SignOutSweepTests(PostgresFixture pg)
{
    private readonly Guid _a = Guid.CreateVersion7();
    private readonly Guid _b = Guid.CreateVersion7();
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddMinutes(-5);

    private sealed class Lister(params Guid[] ids) : IOrganizationLister
    {
        public Task<IReadOnlyList<Guid>> ListIdsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>(ids);
    }

    private sealed class Recording(Func<Guid, Task>? during = null, Func<Guid, bool>? fails = null) : IOrganizationTokenSweep
    {
        public List<Guid> Calls { get; } = [];

        public async Task<int> SweepPersonsAsync(Guid organizationId, CancellationToken cancellationToken)
        {
            Calls.Add(organizationId);
            if (fails?.Invoke(organizationId) == true) { throw new InvalidOperationException("sweep failed"); }
            if (during is not null) { await during(organizationId); }
            return 1;
        }
    }

    private SignOutBacklog Queue() => new(pg.App);

    private SignOutSweepRunner Runner(IOrganizationTokenSweep sweep, params Guid[] organizations) => new(pg.App, new Lister(organizations), Queue(), sweep, NullLogger<SignOutSweepRunner>.Instance);

    private Task<int> SignOutAsync(Guid org, DateTimeOffset at) => new PostgresSessionStore(pg.App).SignOutAllAsync(org, at, CancellationToken.None);

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-28")]
    public async Task Only_organizations_with_a_sign_out_not_yet_swept_are_swept_and_then_they_are_not_pending()
    {
        await SignOutAsync(_a, T0);
        var sweep = new Recording();

        var run = await Runner(sweep, _a, _b).RunOnceAsync(CancellationToken.None);

        Assert.Equal([_a], sweep.Calls);
        Assert.Equal(1, run!.Organizations);
        Assert.Null(await Queue().PendingAsync(_a, CancellationToken.None));

        await Runner(sweep, _a, _b).RunOnceAsync(CancellationToken.None);
        Assert.Equal([_a], sweep.Calls); // not swept again
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-29")]
    public async Task A_new_sign_out_after_a_sweep_is_pending_again()
    {
        await SignOutAsync(_a, T0);
        var sweep = new Recording();
        await Runner(sweep, _a).RunOnceAsync(CancellationToken.None);

        await SignOutAsync(_a, T0.AddMinutes(1));
        Assert.NotNull(await Queue().PendingAsync(_a, CancellationToken.None));
        await Runner(sweep, _a).RunOnceAsync(CancellationToken.None);

        Assert.Equal([_a, _a], sweep.Calls);
        Assert.Null(await Queue().PendingAsync(_a, CancellationToken.None));
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-29")]
    public async Task A_sign_out_that_arrives_during_a_sweep_stays_pending()
    {
        await SignOutAsync(_a, T0);
        var sweep = new Recording(during: org => SignOutAsync(org, T0.AddMinutes(2)));

        await Runner(sweep, _a).RunOnceAsync(CancellationToken.None);

        Assert.NotNull(await Queue().PendingAsync(_a, CancellationToken.None));
        await Runner(new Recording(), _a).RunOnceAsync(CancellationToken.None);
        Assert.Null(await Queue().PendingAsync(_a, CancellationToken.None));
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-30")]
    public async Task A_failure_in_one_organization_leaves_it_pending_and_does_not_stop_the_others()
    {
        await SignOutAsync(_a, T0);
        await SignOutAsync(_b, T0);
        var failing = true;
        var sweep = new Recording(fails: org => org == _a && failing);

        var run = await Runner(sweep, _a, _b).RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, run!.Organizations);
        Assert.Equal(1, run.Failed);
        Assert.NotNull(await Queue().PendingAsync(_a, CancellationToken.None));
        Assert.Null(await Queue().PendingAsync(_b, CancellationToken.None));

        failing = false;
        await Runner(sweep, _a, _b).RunOnceAsync(CancellationToken.None);
        Assert.Null(await Queue().PendingAsync(_a, CancellationToken.None));
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-31")]
    public async Task Only_one_instance_sweeps_at_a_time()
    {
        await SignOutAsync(_a, T0);
        var sweep = new Recording();
        await using var holder = await pg.App.OpenConnectionAsync();
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder))
        {
            take.Parameters.AddWithValue("key", SignOutSweepRunner.LockKey);
            await take.ExecuteScalarAsync();
        }

        Assert.Null(await Runner(sweep, _a).RunOnceAsync(CancellationToken.None));
        Assert.Empty(sweep.Calls);
        Assert.NotNull(await Queue().PendingAsync(_a, CancellationToken.None));

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", holder))
        {
            release.Parameters.AddWithValue("key", SignOutSweepRunner.LockKey);
            await release.ExecuteScalarAsync();
        }

        Assert.NotNull(await Runner(sweep, _a).RunOnceAsync(CancellationToken.None));
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-28")]
    public async Task The_oldest_pending_sign_out_is_reported_so_that_a_stopped_Worker_is_seen()
    {
        await SignOutAsync(_a, T0);
        var runner = Runner(new Recording(fails: _ => true), _a);

        var run = await runner.RunOnceAsync(CancellationToken.None);

        Assert.Equal(T0, run!.OldestPending!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-26")]
    public async Task The_sign_out_gate_the_real_store_reports_is_the_time_of_the_sign_out()
    {
        var store = new PostgresSessionStore(pg.App);
        Assert.Null(await store.SignedOutBeforeAsync(_a, CancellationToken.None));

        await store.SignOutAllAsync(_a, T0, CancellationToken.None);

        Assert.Equal(T0, (await store.SignedOutBeforeAsync(_a, CancellationToken.None))!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Null(await store.SignedOutBeforeAsync(_b, CancellationToken.None));
    }
}
