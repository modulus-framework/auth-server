using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Metrics;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// FR-RLM-010: the Worker's job. The database is shared with the other tests of this collection, so a run may also work on organizations they left; the tests look at their own, and at
/// how the reported numbers change.
/// </summary>
public partial class ErasureDataTests
{
    private static readonly IOrganizationErasureStep[] JobSteps = [.. Steps, KeyRecordsErasure.Step];

    private sealed class ShiftedClock : IClock
    {
        public TimeSpan Ahead { get; set; }

        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow + Ahead;
    }

    private sealed class Worker(ServiceProvider provider, ShiftedClock clock) : IAsyncDisposable
    {
        public ShiftedClock Clock => clock;

        public OrganizationErasureJob Job => provider.GetRequiredService<OrganizationErasureJob>();

        public PrometheusRegistry Metrics => provider.GetRequiredService<PrometheusRegistry>();

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    private string EraserConnection => new NpgsqlConnectionStringBuilder(pg.AdminConnectionString) { Options = "-c role=synvro_eraser", MaxPoolSize = 3 }.ConnectionString;

    /// <summary>The services the Worker registers for the job, and nothing a web host would add.</summary>
    private Worker StartWorker(bool enabled = true, string? eraser = null)
    {
        var clock = new ShiftedClock();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock>(clock);
        services.AddSynvroPersistence(pg.AppConnectionString);
        services.AddSynvroMetrics();
        services.AddOrganizationErasureJob(new ErasureSettings(enabled, enabled ? eraser ?? EraserConnection : eraser), JobSteps);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _ = provider.GetRequiredService<PrometheusRegistry>();
        return new Worker(provider, clock);
    }

    private static long Metric(Worker worker, string name) =>
        long.Parse(Regex.Match(worker.Metrics.Render(), $"(?m)^{name} ([0-9]+)").Groups[1] is { Success: true } value ? value.Value : "-1", CultureInfo.InvariantCulture);

    /// <summary>Past its grace period and not started, with a key record and rows everywhere, as after <c>:delete</c> and thirty days.</summary>
    private async Task<Guid> DueAsync()
    {
        var id = await SeededAsync(started: false);
        await SqlAsync(KeyRow, id);
        return id;
    }

    private async Task<bool> IsStartedAsync(Guid organization) =>
        await TextAsync("SELECT (erasure_started_at IS NOT NULL)::text FROM organizations.organizations WHERE id = @o", organization) == "true";

    /// <summary>Delivers or drops what is pending, as the web host's dispatcher does.</summary>
    private Task SettleEventsAsync() => DrainAsync(Dispatcher(new Recording("it.nobody." + Guid.NewGuid().ToString("N"))));

    [Fact]
    [Trait("AS", "AS-RLM-31")]
    public async Task While_erasure_is_off_nothing_is_started_or_removed_and_the_overdue_are_counted()
    {
        await using var worker = StartWorker(enabled: false);
        var before = (await worker.Job.RunAsync(default)).Overdue;
        var id = await DueAsync();
        var rows = await SnapshotAsync(Named, id);

        var run = await worker.Job.RunAsync(default);

        Assert.Equal(before + 1, run.Overdue);
        Assert.Equal(before + 1, Metric(worker, "synvro_erasure_organizations_overdue"));
        Assert.Equal((0, 0, 0), (run.Started, run.Completed, run.Failed));
        Assert.False(await IsStartedAsync(id));
        Assert.Equal("PendingDeletion", await StatusAsync(id));
        foreach (var table in Named)
        {
            Assert.Equal(rows[table], await RowsAsync(table, id));
        }

        Assert.True(Metric(worker, "synvro_erasure_run_last_success_timestamp_seconds") > 0);
    }

    /// <summary>Switching it off again must not hide an erasure that was left half done.</summary>
    [Fact]
    [Trait("AS", "AS-RLM-38")]
    public async Task A_started_erasure_older_than_a_day_is_counted_even_while_erasure_is_off()
    {
        await using var worker = StartWorker(enabled: false);
        var before = (await worker.Job.RunAsync(default)).Stalled;
        await SeededAsync();
        Assert.Equal(before, (await worker.Job.RunAsync(default)).Stalled); // started just now

        worker.Clock.Ahead = TimeSpan.FromHours(25);
        var run = await worker.Job.RunAsync(default);

        Assert.True(run.Stalled > before);
        Assert.Equal(run.Stalled, Metric(worker, "synvro_erasure_organizations_stalled"));
    }

    [Fact]
    [Trait("AS", "AS-RLM-34")]
    public async Task The_job_starts_nothing_before_the_grace_period_ends_or_under_a_legal_hold()
    {
        var early = await DueAsync();
        await SqlAsync("UPDATE organizations.organizations SET delete_after = now() + interval '1 hour' WHERE id = @o", early);
        var held = await DueAsync();
        await SqlAsync("UPDATE organizations.organizations SET legal_hold_reason = 'case 7' WHERE id = @o", held);
        var rows = await SnapshotAsync(Named, held);
        await using var worker = StartWorker();

        await worker.Job.RunAsync(default);

        Assert.False(await IsStartedAsync(early));
        Assert.False(await IsStartedAsync(held));
        foreach (var table in Named)
        {
            Assert.Equal(rows[table], await RowsAsync(table, held));
        }

        await SqlAsync("UPDATE organizations.organizations SET legal_hold_reason = NULL WHERE id = @o", held); // leave nothing odd behind
    }

    [Fact]
    [Trait("FR", "FR-RLM-013")]
    [Trait("AS", "AS-RLM-47")]
    public async Task After_a_hold_is_released_the_job_waits_seven_days_without_failing_and_reports_the_release()
    {
        var id = await DueAsync();
        await using var worker = StartWorker();
        await using var off = StartWorker(enabled: false);
        await off.Job.RunAsync(default);
        var before = Metric(off, "synvro_erasure_holds_released_recently");
        await SqlAsync("UPDATE organizations.organizations SET legal_hold_reason = 'case 7' WHERE id = @o", id);
        await SqlAsync("UPDATE organizations.organizations SET legal_hold_reason = NULL WHERE id = @o", id);

        await off.Job.RunAsync(default);
        var run = await worker.Job.RunAsync(default);

        Assert.True(before >= 0, "the metric must be reported also at zero");
        Assert.Equal(before + 1, Metric(off, "synvro_erasure_holds_released_recently")); // also while erasure is off
        Assert.False(await IsStartedAsync(id));
        Assert.Equal("0", await TextAsync("SELECT count(*)::text FROM audit.audit_events WHERE target_id = @o::text AND action = 'organization.erasure.start'", id));
        Assert.Equal(0, run.Failed);

        await SqlAsync("UPDATE organizations.organizations SET legal_hold_released_at = now() - interval '7 days 1 second' WHERE id = @o", id);
        await off.Job.RunAsync(default);
        await worker.Job.RunAsync(default);

        Assert.Equal(before, Metric(off, "synvro_erasure_holds_released_recently"));
        Assert.True(await IsStartedAsync(id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-37")]
    [Trait("AS", "AS-RLM-39")]
    public async Task From_the_end_of_the_grace_period_to_Deleted_with_the_operator_in_between()
    {
        var id = await DueAsync();
        await StockOpenBaoAsync(id); // before the start: afterwards the record cannot be changed by the application, and the test writes as the owner
        await using var worker = StartWorker();

        var first = await worker.Job.RunAsync(default);

        Assert.True(first.Started >= 1);
        Assert.True(await IsStartedAsync(id));
        Assert.Equal("1", await TextAsync("SELECT count(*)::text FROM audit.audit_events WHERE organization_id IS NULL AND target_id = @o::text AND action = 'organization.erasure.start' AND actor_type = 'system'", id));

        await SettleEventsAsync();
        var second = await worker.Job.RunAsync(default);

        Assert.True(second.WaitingForOperator >= 1);
        Assert.Equal(second.WaitingForOperator, Metric(worker, "synvro_erasure_organizations_waiting_for_operator"));
        Assert.Equal("PendingDeletion", await StatusAsync(id));
        Assert.Equal(ErasureStepNames.Data.Order(StringComparer.Ordinal), (await RecordedStepsAsync(id)).Order(StringComparer.Ordinal));

        await DestroyAsync(id);
        var third = await worker.Job.RunAsync(default);

        Assert.True(third.Completed >= 1);
        Assert.Equal("gone", await StatusAsync(id));
        Assert.Empty(await RowsAsync("keys.key_versions", id));
        Assert.Single(await RowsAsync("organizations.organization_tombstones", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-38")]
    public async Task One_organization_that_keeps_failing_holds_up_no_other_and_is_counted_after_a_day()
    {
        var broken = await DueAsync();
        var healthy = await DueAsync();
        await StockOpenBaoAsync(healthy);
        var trigger = "it_fail_" + broken.ToString("N");
        await SqlAsync(
            $"""
            CREATE FUNCTION public.{trigger}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'this row will not go'; END $f$;
            CREATE TRIGGER {trigger} BEFORE DELETE ON sessions.sessions FOR EACH ROW WHEN (OLD.organization_id = '{broken}') EXECUTE FUNCTION public.{trigger}()
            """, broken);
        try
        {
            await using var worker = StartWorker();
            await worker.Job.RunAsync(default);
            await SettleEventsAsync();

            var run = await worker.Job.RunAsync(default);

            Assert.True(run.Failed >= 1);
            var done = await RecordedStepsAsync(healthy);
            Assert.Equal(ErasureStepNames.Data.Order(StringComparer.Ordinal), done.Order(StringComparer.Ordinal));
            // The failing step stops neither the other steps of its own organization.
            Assert.Equal(ErasureStepNames.Data.Where(s => s != "sessions").Order(StringComparer.Ordinal), (await RecordedStepsAsync(broken)).Order(StringComparer.Ordinal));
            Assert.NotEmpty(await RowsAsync("sessions.sessions", broken));
            await DestroyAsync(healthy);

            await worker.Job.RunAsync(default);

            Assert.Equal("gone", await StatusAsync(healthy));
            Assert.Equal("PendingDeletion", await StatusAsync(broken));
            var stalledBefore = (await worker.Job.RunAsync(default)).Stalled;
            worker.Clock.Ahead = TimeSpan.FromHours(25);
            Assert.True((await worker.Job.RunAsync(default)).Stalled > stalledBefore);
        }
        finally
        {
            await SqlAsync($"DROP TRIGGER {trigger} ON sessions.sessions; DROP FUNCTION public.{trigger}()", broken);
        }
    }

    /// <summary>A start cannot be undone, so nothing is started over a connection that could not finish, or one with more rights than the eraser.</summary>
    [Theory]
    [Trait("AS", "AS-RLM-34")]
    [InlineData("unreachable")]
    [InlineData("too-powerful")]
    public async Task Nothing_is_started_unless_the_eraser_connection_works_and_is_the_eraser(string fault)
    {
        var id = await DueAsync();
        var connection = fault == "unreachable"
            ? "Host=127.0.0.1;Port=1;Database=x;Username=synvro_eraser;Password=x;Timeout=2"
            : pg.AdminConnectionString;
        await using var worker = StartWorker(eraser: connection);

        await Assert.ThrowsAnyAsync<Exception>(() => worker.Job.RunAsync(default));

        Assert.False(await IsStartedAsync(id));
        // What is overdue is still reported.
        Assert.True(Metric(worker, "synvro_erasure_organizations_overdue") > 0);
        Assert.Equal(-1, Metric(worker, "synvro_erasure_run_last_success_timestamp_seconds"));
    }

    [Theory]
    [Trait("AS", "AS-RLM-31")]
    [InlineData(null)]
    [InlineData(" ")]
    public void Switching_erasure_on_without_an_eraser_connection_stops_the_host(string? connection)
    {
        var refused = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddOrganizationErasureJob(new ErasureSettings(true, connection), JobSteps));

        Assert.Contains("Database:EraserConnectionString", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AS", "AS-RLM-33")]
    public void Switching_erasure_on_with_a_step_missing_stops_the_host()
    {
        var refused = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddOrganizationErasureJob(new ErasureSettings(true, EraserConnection), [.. JobSteps.Where(s => s.Name != "mfa")]));

        Assert.Contains("mfa", refused.Message, StringComparison.Ordinal);
    }
}
