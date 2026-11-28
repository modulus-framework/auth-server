using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// The operator command <c>password-benchmark</c> of the web host (FR-USR-003; ADR-004: the cost is chosen by benchmark, about 100 ms per hash on the operator's hardware). It times the
/// product's own hasher: the configured cost one hash at a time and with every place for simultaneous hashes in use, and other costs for comparison. It judges nothing and changes nothing.
/// </summary>
public static class PasswordBenchmarkCommand
{
    public const string Name = "password-benchmark";

    private const int DefaultSamples = 20;
    private const int MaxSamples = 1000;
    private const string Password = "a password used only for timing";
    private const string Usage = $"usage: {Name} [--samples 1-1000] [--configured-only]";

    /// <summary>Costs shown beside the configured one, from the lowest accepted upwards.</summary>
    public static IReadOnlyList<(int MemoryKiB, int Iterations)> Candidates { get; } =
        [(Argon2Options.MinMemoryKiB, Argon2Options.MinIterations), (47104, 2), (65536, 2), (65536, 3), (65536, 4), (131072, 3), (Argon2Options.MaxMemoryKiB, 3)];

    /// <summary>Exit code 0 when measured, 1 for a cost the host would refuse, 2 for arguments it does not understand.</summary>
    public static int Run(IReadOnlyList<string> arguments, Argon2Options options, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        var samples = DefaultSamples;
        var compare = true;
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] == "--configured-only")
            {
                compare = false;
            }
            else if (arguments[i] != "--samples" || ++i >= arguments.Count || !int.TryParse(arguments[i], NumberStyles.None, CultureInfo.InvariantCulture, out samples) || samples is < 1 or > MaxSamples)
            {
                error.WriteLine(Usage);
                return 2;
            }
        }

        Argon2idPasswordHasher configured;
        try
        {
            configured = new Argon2idPasswordHasher(options);
        }
        catch (ArgumentOutOfRangeException refused)
        {
            error.WriteLine(refused.Message);
            return 1;
        }

        using (configured)
        {
            Line(output, $"machine: {Environment.ProcessorCount} processors, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.OSDescription}");
            Line(output, $"configured: m={options.MemoryKiB} KiB, t={options.Iterations}, p=1, at most {options.MaxConcurrent} at once");
            Line(output, $"memory for hashes running at once: {(long)options.MemoryKiB * options.MaxConcurrent / 1024} MiB (beside what the host needs otherwise)");
            Time(configured); // the first hash also loads the library

            Line(output, $"one at a time ({samples} hashes): {Summary(Times(configured, samples))}");

            // A thread per place: the hasher computes on the calling thread.
            var together = new double[options.MaxConcurrent][];
            var threads = Enumerable.Range(0, options.MaxConcurrent).Select(place => new Thread(() => together[place] = Times(configured, samples))).ToArray();
            var clock = Stopwatch.StartNew();
            Array.ForEach(threads, thread => thread.Start());
            Array.ForEach(threads, thread => thread.Join());
            var seconds = clock.Elapsed.TotalSeconds;
            var all = together.SelectMany(times => times).ToArray();
            Line(output, $"{options.MaxConcurrent} at once ({all.Length} hashes): {Summary(all)}, {all.Length / seconds:F1} hashes per second");
        }

        foreach (var (memory, iterations) in compare ? Candidates : [])
        {
            using var other = new Argon2idPasswordHasher(new Argon2Options { MemoryKiB = memory, Iterations = iterations, MaxConcurrent = 1 });
            Line(output, $"compared m={memory} KiB, t={iterations}: {Summary(Times(other, samples))}");
        }

        return 0;
    }

    private static double[] Times(Argon2idPasswordHasher hasher, int count) => Enumerable.Range(0, count).Select(_ => Time(hasher)).ToArray();

    /// <summary>Milliseconds one hash took.</summary>
    private static double Time(Argon2idPasswordHasher hasher)
    {
        var started = Stopwatch.GetTimestamp();
        hasher.HashAsync(Password, CancellationToken.None).GetAwaiter().GetResult();
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private static string Summary(double[] times)
    {
        var sorted = times.Order().ToArray();
        var median = (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        return string.Create(CultureInfo.InvariantCulture, $"median {median:F0} ms, slowest {sorted[^1]:F0} ms");
    }

    private static void Line(TextWriter output, FormattableString text) => output.WriteLine(FormattableString.Invariant(text));
}
