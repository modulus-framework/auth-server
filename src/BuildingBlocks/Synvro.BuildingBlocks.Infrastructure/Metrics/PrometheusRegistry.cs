using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace Synvro.BuildingBlocks.Infrastructure.Metrics;

/// <summary>Collects <c>Synvro.*</c> meters in-process and renders the Prometheus text exposition format (no third-party exporter).</summary>
public sealed class PrometheusRegistry : IDisposable
{
    private static readonly double[] Buckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10];

    private readonly MeterListener _listener = new();
    private readonly object _gate = new();
    private readonly object _collecting = new();
    private readonly SortedDictionary<string, double> _gauges = [];
    private readonly SortedDictionary<string, double> _counters = [];
    private readonly SortedDictionary<string, Histogram> _histograms = [];
    private readonly Dictionary<string, string> _help = [];

    private sealed class Histogram
    {
        public long[] Counts { get; } = new long[Buckets.Length];

        public long Count { get; set; }

        public double Sum { get; set; }
    }

    public PrometheusRegistry()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name.StartsWith("Synvro.", StringComparison.Ordinal))
            {
                lock (_gate)
                {
                    _help[Name(instrument)] = instrument.Description ?? instrument.Name;
                }

                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Record(i, v, tags));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Record(i, v, tags));
        _listener.Start();
    }

    private static string Name(Instrument instrument) => instrument.Name.Replace('.', '_');

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var name = Name(instrument);
        var labels = FormatLabels(tags);
        lock (_gate)
        {
            if (instrument.IsObservable)
            {
                _gauges[name + labels] = value; // read afresh at each scrape: the latest value, never a sum
            }
            else if (instrument is Counter<long> or Counter<double>)
            {
                var key = name + labels;
                _counters[key] = _counters.GetValueOrDefault(key) + value;
            }
            else
            {
                var key = name + labels;
                if (!_histograms.TryGetValue(key, out var h))
                {
                    _histograms[key] = h = new Histogram();
                }

                h.Count++;
                h.Sum += value;
                for (var b = 0; b < Buckets.Length; b++)
                {
                    if (value <= Buckets[b])
                    {
                        h.Counts[b]++;
                    }
                }
            }
        }
    }

    private static string FormatLabels(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.IsEmpty)
        {
            return string.Empty;
        }

        var ordered = tags.ToArray().OrderBy(t => t.Key, StringComparer.Ordinal);
        return "{" + string.Join(",", ordered.Select(t => $"{t.Key}=\"{Escape(Convert.ToString(t.Value, CultureInfo.InvariantCulture))}\"")) + "}";
    }

    private static string Escape(string? value) =>
        (value ?? string.Empty).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    public string Render()
    {
        lock (_collecting)
        {
            lock (_gate)
            {
                _gauges.Clear(); // a gauge that reports nothing now is gone
            }

            _listener.RecordObservableInstruments(); // outside _gate: it runs the instruments' callbacks
            return Format();
        }
    }

    private string Format()
    {
        var sb = new StringBuilder();
        lock (_gate)
        {
            foreach (var (key, value) in _gauges)
            {
                var name = key.Split('{')[0];
                if (!sb.ToString().Contains($"# TYPE {name} ", StringComparison.Ordinal))
                {
                    sb.Append("# HELP ").Append(name).Append(' ').AppendLine(_help.GetValueOrDefault(name, name));
                    sb.Append("# TYPE ").Append(name).AppendLine(" gauge");
                }

                sb.Append(key).Append(' ').AppendLine(value.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var (key, value) in _counters)
            {
                var name = key.Split('{')[0];
                if (!sb.ToString().Contains($"# TYPE {name} ", StringComparison.Ordinal))
                {
                    sb.Append("# HELP ").Append(name).Append(' ').AppendLine(_help.GetValueOrDefault(name, name));
                    sb.Append("# TYPE ").Append(name).AppendLine(" counter");
                }

                sb.Append(key).Append(' ').AppendLine(value.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var (key, h) in _histograms)
            {
                var brace = key.IndexOf('{', StringComparison.Ordinal);
                var name = brace < 0 ? key : key[..brace];
                var inner = brace < 0 ? string.Empty : key[(brace + 1)..^1];
                if (!sb.ToString().Contains($"# TYPE {name} ", StringComparison.Ordinal))
                {
                    sb.Append("# HELP ").Append(name).Append(' ').AppendLine(_help.GetValueOrDefault(name, name));
                    sb.Append("# TYPE ").Append(name).AppendLine(" histogram");
                }

                string Labels(string extra) => "{" + string.Join(",", new[] { inner, extra }.Where(s => s.Length > 0)) + "}";
                for (var b = 0; b < Buckets.Length; b++)
                {
                    sb.Append(name).Append("_bucket").Append(Labels($"le=\"{Buckets[b].ToString(CultureInfo.InvariantCulture)}\"")).Append(' ').AppendLine(h.Counts[b].ToString(CultureInfo.InvariantCulture));
                }

                sb.Append(name).Append("_bucket").Append(Labels("le=\"+Inf\"")).Append(' ').AppendLine(h.Count.ToString(CultureInfo.InvariantCulture));
                sb.Append(name).Append("_sum").Append(Labels(string.Empty).Replace("{}", string.Empty, StringComparison.Ordinal)).Append(' ').AppendLine(h.Sum.ToString(CultureInfo.InvariantCulture));
                sb.Append(name).Append("_count").Append(Labels(string.Empty).Replace("{}", string.Empty, StringComparison.Ordinal)).Append(' ').AppendLine(h.Count.ToString(CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    public void Dispose() => _listener.Dispose();
}
