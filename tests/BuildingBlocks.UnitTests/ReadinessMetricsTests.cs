using System.Diagnostics.Metrics;
using Synvro.BuildingBlocks.Infrastructure.Health;

namespace Synvro.BuildingBlocks.UnitTests;

public class ReadinessMetricsTests
{
    [Fact]
    [Trait("FR", "FR-OPS-003")]
    [Trait("AS", "AS-OPS-03")]
    public void Readiness_reports_each_dependency_as_one_when_up_and_zero_otherwise()
    {
        using var metrics = new ReadinessMetrics();
        var seen = new Dictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "synvro.readiness.status")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => seen[(string)tags[0].Value!] = value);
        listener.Start();

        listener.RecordObservableInstruments();
        Assert.Empty(seen); // absent until known

        metrics.Report(new HealthReport(HealthState.Down,
            [new("postgres", HealthState.Up, null, null), new("openbao", HealthState.Down, null, "timeout"), new("valkey", HealthState.Degraded, null, null)],
            "test", DateTimeOffset.UnixEpoch));
        listener.RecordObservableInstruments();

        Assert.Equal(new Dictionary<string, long> { ["postgres"] = 1, ["openbao"] = 0, ["valkey"] = 0 }, seen);
    }
}
