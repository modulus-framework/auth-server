using System.Diagnostics.Metrics;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-OPS-003 on a real database, signed in as the hosts do (<c>synvro_app</c>): what the Worker reports for the outbox and key age alerts. Other tests share the tables.</summary>
[Collection("postgres")]
[Trait("FR", "FR-OPS-003")]
[Trait("AS", "AS-OPS-03")]
public class OperationsMetricsTests(PostgresFixture pg)
{
    private sealed class Gauges : IDisposable
    {
        private readonly MeterListener _listener = new();

        public Gauges(string meter)
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == meter)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((i, value, tags, _) => Values[Key(i, tags)] = value);
            _listener.SetMeasurementEventCallback<double>((i, value, tags, _) => Values[Key(i, tags)] = value);
            _listener.Start();
        }

        public Dictionary<string, double> Values { get; } = new(StringComparer.Ordinal);

        public void Read()
        {
            Values.Clear();
            _listener.RecordObservableInstruments();
        }

        private static string Key(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            tags.IsEmpty ? instrument.Name : $"{instrument.Name}:{tags[0].Value}";

        public void Dispose() => _listener.Dispose();
    }

    private async Task OwnerAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task The_outbox_watch_reports_the_age_of_the_oldest_pending_message_and_the_dead_lettered_ones()
    {
        using var metrics = new OutboxMetrics();
        using var gauges = new Gauges("Synvro.Outbox");
        var watch = new OutboxWatch(pg.App, metrics, TimeProvider.System);
        gauges.Read();
        Assert.Empty(gauges.Values); // absent until known

        await watch.RunAsync(CancellationToken.None);
        gauges.Read();
        var deadBefore = gauges.Values["synvro.outbox.dead_lettered"];

        Guid[] ids = [Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7()];
        try
        {
            // Not due for a day: the dispatcher of another test must not take it. Waiting for a retry still counts as lag.
            await OwnerAsync("INSERT INTO core.outbox_messages (id, type, payload, correlation_id, state, available_at, created_at) VALUES (@id, 'test.watch', '{}', 'watch', 'Pending', now() + interval '1 day', now() - interval '1 hour')", ("id", ids[0]));
            await OwnerAsync("INSERT INTO core.outbox_messages (id, type, payload, correlation_id, state, created_at) VALUES (@id, 'test.watch', '{}', 'watch', 'DeadLettered', now() - interval '2 days')", ("id", ids[1]));
            await OwnerAsync("INSERT INTO core.outbox_messages (id, type, payload, correlation_id, state, created_at) VALUES (@id, 'test.watch', '{}', 'watch', 'Dispatched', now() - interval '3 days')", ("id", ids[2]));

            await watch.RunAsync(CancellationToken.None);
            gauges.Read();

            Assert.InRange(gauges.Values["synvro.outbox.oldest_pending.age.seconds"], 3600, 2 * 86400); // the dispatched one, older, does not count
            Assert.Equal(deadBefore + 1, gauges.Values["synvro.outbox.dead_lettered"]);
            Assert.True(gauges.Values["synvro.outbox.watch.last_success.timestamp.seconds"] > 0);
        }
        finally
        {
            await OwnerAsync("DELETE FROM core.outbox_messages WHERE id = ANY(@ids)", ("ids", ids));
        }
    }

    [Fact]
    public async Task The_key_watch_reports_the_oldest_active_keys_age_as_a_share_of_the_rotation_age()
    {
        using var metrics = new KeyAgeMetrics();
        using var gauges = new Gauges("Synvro.Keys");
        var watch = new KeyAgeWatch(pg.App, KeyPolicy.Default, metrics, TimeProvider.System);
        var organization = Guid.CreateVersion7();
        async Task KeyAsync(string state, int days) => await OwnerAsync(
            "INSERT INTO keys.key_versions (id, organization_id, kid, purpose, algorithm, state, public_jwk, vault_ref, created_at) VALUES (@id, @org, @kid, 'signing', 'ES256', @state, '{}', 'watch', now() - make_interval(days => @days))",
            ("id", Guid.CreateVersion7()), ("org", organization), ("kid", Guid.NewGuid().ToString("N")), ("state", state), ("days", days));
        try
        {
            await KeyAsync("Active", 135);
            await KeyAsync("Retired", 3000); // only keys in use age

            await watch.RunAsync(CancellationToken.None);
            gauges.Read();

            Assert.InRange(gauges.Values["synvro.keys.active.age_ratio:signing"], 1.49, 1.6); // 135 of 90 days
            Assert.True(gauges.Values["synvro.keys.watch.last_success.timestamp.seconds"] > 0);
        }
        finally
        {
            await OwnerAsync("DELETE FROM keys.key_versions WHERE organization_id = @org", ("org", organization));
        }
    }
}
