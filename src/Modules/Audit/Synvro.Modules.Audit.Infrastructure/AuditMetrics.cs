using System.Diagnostics.Metrics;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>
/// What the Worker reports about the audit chains, for the alerts in <c>deploy/prometheus/</c>. Gauges, so that a broken chain shows from the first scrape; each is absent until it is
/// known. No labels: chain names are organization ids, which belong in the log.
/// </summary>
public sealed class AuditMetrics : IDisposable
{
    private readonly Meter _meter = new("Synvro.Audit");
    private readonly Counter<long> _addressesDeleted;
    private readonly object _gate = new();
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private long? _failedCount;
    private long? _unchecked;
    private long? _anchorsUnavailable;
    private long? _checkedAt;
    private long? _exportedAt;
    private long? _addressesRunAt;

    public AuditMetrics()
    {
        Gauge("synvro.audit.chains.failed", "Audit chains that failed their last completed integrity check", () => _failedCount);
        Gauge("synvro.audit.chains.unchecked", "Audit chains the last run could not check", () => _unchecked);
        Gauge("synvro.audit.anchors.unavailable", "1 when the last run had no anchors to compare with", () => _anchorsUnavailable);
        Gauge("synvro.audit.check.last_success.timestamp.seconds", "When a run last checked every chain, whatever it found", () => _checkedAt);
        Gauge("synvro.audit.anchor_export.last_success.timestamp.seconds", "When every chain last had the anchor of the day", () => _exportedAt);
        Gauge("synvro.audit.address_retention.last_success.timestamp.seconds", "When a run last deleted every client address past its period", () => _addressesRunAt);
        _addressesDeleted = _meter.CreateCounter<long>("synvro.audit.addresses.deleted.total", description: "Client addresses deleted because their period ended");
    }

    private void Gauge(string name, string description, Func<long?> value) =>
        _meter.CreateObservableGauge(
            name,
            () =>
            {
                lock (_gate)
                {
                    return value() is { } known ? new[] { new Measurement<long>(known) } : [];
                }
            },
            unit: null,
            description);

    public void Checked(AuditCheckReport report, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(report);
        lock (_gate)
        {
            // A chain stays failed until a check of it passes: a check that could not run clears nothing.
            foreach (var (chain, outcome) in report.Chains)
            {
                if (outcome == AuditCheckOutcome.Failed)
                {
                    _failed.Add(chain);
                }
                else if (outcome == AuditCheckOutcome.Passed)
                {
                    _failed.Remove(chain);
                }
            }

            _failedCount = _failed.Count;
            _unchecked = report.Chains.Values.Count(o => o == AuditCheckOutcome.Unchecked);
            _anchorsUnavailable = report.AnchorsAvailable ? 0 : 1;
            if (_unchecked == 0)
            {
                _checkedAt = at.ToUnixTimeSeconds();
            }
        }
    }

    public void AnchorsExported(DateTimeOffset at)
    {
        lock (_gate)
        {
            _exportedAt = at.ToUnixTimeSeconds();
        }
    }

    public void AddressesDeleted(long count) => _addressesDeleted.Add(count);

    public void AddressRetentionRan(DateTimeOffset at)
    {
        lock (_gate)
        {
            _addressesRunAt = at.ToUnixTimeSeconds();
        }
    }

    public void Dispose() => _meter.Dispose();
}
