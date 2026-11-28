using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Modules.UsersCredentials.Tests;

/// <summary>FR-USR-003, ADR-004: the operator command that measures what password hashing costs on a machine. The times themselves depend on the machine and are not asserted.</summary>
[Trait("FR", "FR-USR-003")]
public sealed class PasswordBenchmarkTests
{
    private static (int Exit, string Output, string Error) Run(Argon2Options options, params string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = PasswordBenchmarkCommand.Run(arguments, options, output, error);
        return (exit, output.ToString(), error.ToString());
    }

    private static Argon2Options Cheapest(int concurrent = 2) => new() { MemoryKiB = Argon2Options.MinMemoryKiB, Iterations = Argon2Options.MinIterations, MaxConcurrent = concurrent };

    [Fact]
    public void It_reports_the_configured_cost_alone_and_with_every_place_in_use()
    {
        var (exit, output, error) = Run(Cheapest(), "--samples", "3", "--configured-only");

        Assert.Equal(0, exit);
        Assert.Empty(error);
        Assert.Contains("configured: m=19456 KiB, t=2, p=1, at most 2 at once", output, StringComparison.Ordinal);
        Assert.Matches(@"one at a time \(3 hashes\): median \d+ ms, slowest \d+ ms", output);
        Assert.Matches(@"2 at once \(6 hashes\): median \d+ ms, slowest \d+ ms, \d+\.\d hashes per second", output);
        Assert.Contains("memory for hashes running at once: 38 MiB", output, StringComparison.Ordinal);
        Assert.DoesNotContain("compared", output, StringComparison.Ordinal);
    }

    [Fact]
    public void It_compares_other_costs_none_of_which_the_host_would_refuse()
    {
        var (exit, output, _) = Run(Cheapest(1), "--samples", "1");

        Assert.Equal(0, exit);
        Assert.NotEmpty(PasswordBenchmarkCommand.Candidates);
        foreach (var (memory, iterations) in PasswordBenchmarkCommand.Candidates)
        {
            Assert.InRange(memory, Argon2Options.MinMemoryKiB, Argon2Options.MaxMemoryKiB);
            Assert.InRange(iterations, Argon2Options.MinIterations, Argon2Options.MaxIterations);
            Assert.Matches($@"compared m={memory} KiB, t={iterations}: median \d+ ms", output);
        }
    }

    [Theory]
    [InlineData("--samples")]
    [InlineData("--samples", "0")]
    [InlineData("--samples", "1001")]
    [InlineData("--samples", "ten")]
    [InlineData("--fast")]
    public void Arguments_it_does_not_understand_measure_nothing(params string[] arguments)
    {
        var (exit, output, error) = Run(Cheapest(), arguments);

        Assert.Equal(2, exit);
        Assert.Empty(output);
        Assert.Contains("usage: password-benchmark", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cost_the_host_would_refuse_is_not_measured()
    {
        var (exit, output, error) = Run(new Argon2Options { MemoryKiB = 1024 });

        Assert.Equal(1, exit);
        Assert.Empty(output);
        Assert.Contains("Passwords:Argon2:MemoryKiB", error, StringComparison.Ordinal);
    }
}
