using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.BuildingBlocks.Infrastructure.Metrics;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Host.Web.Tests;

/// <summary>What <c>deploy/prometheus/password-alerts.yml</c> watches (FR-USR-003, AS-USR-32): whether a breached-password list is loaded, and the checks that could not be made.</summary>
public sealed class BreachedPasswordMetricsTests : IDisposable
{
    private readonly string _list = Path.Combine(Path.GetTempPath(), "synvro-breached-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => File.Delete(_list);

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-32")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whether_a_list_is_loaded_and_the_failure_count_are_reported_from_the_start(bool loaded)
    {
        await File.WriteAllTextAsync(_list, "5BAA61E4C9B93F3F0682250B6CF8331B7EE68FD8:1\n");
        using var host = new HostBuilder().ConfigureServices(s =>
        {
            s.AddSynvroMetrics();
            s.AddSingleton<IBreachedPasswords>(loaded ? BreachedPasswordList.Open(_list) : new NoBreachedPasswords());
            s.AddSingleton<BreachedPasswordReport>();
            s.AddHostedService(sp => sp.GetRequiredService<BreachedPasswordReport>());
        }).Build();
        // As in the web host, the registry listens before the services start.
        var registry = host.Services.GetRequiredService<PrometheusRegistry>();
        await host.StartAsync();

        var rendered = registry.Render();

        Assert.Matches($"(?m)^synvro_passwords_breached_list_loaded {(loaded ? 1 : 0)}\r?$", rendered);
        Assert.Matches("(?m)^synvro_passwords_breached_check_failures_total [0-9]+\r?$", rendered);
    }

    private sealed class Log : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => categoryName.EndsWith(nameof(BreachedPasswordReport), StringComparison.Ordinal) ? this : NullLogger.Instance;

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Enqueue((logLevel, formatter(state, exception) + exception));

        public void Dispose()
        {
        }
    }

    private sealed class Broken : IBreachedPasswords
    {
        public Task<bool> ContainsAsync(string password, CancellationToken cancellationToken) => throw new BreachedListUnavailableException("the file cannot be read", new IOException("secret detail of the disk"));
    }

    private static double Failures(PrometheusRegistry registry) =>
        double.Parse(Regex.Match(registry.Render(), "(?m)^synvro_passwords_breached_check_failures_total ([0-9]+)").Groups[1].Value, CultureInfo.InvariantCulture);

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-53")]
    public async Task A_large_list_that_fails_the_full_check_after_the_start_is_logged_counted_and_no_longer_reported_as_loaded()
    {
        // Ascending hashes but for two neighbours, which the sample at start does not compare.
        var lines = Enumerable.Range(1, 20000).Select(i => i.ToString("X40", CultureInfo.InvariantCulture)).ToList();
        (lines[7003], lines[7004]) = (lines[7004], lines[7003]);
        await File.WriteAllTextAsync(_list, string.Join('\n', lines) + "\n");
        var log = new Log();
        using var host = new HostBuilder().ConfigureLogging(l => l.AddProvider(log)).ConfigureServices(s =>
        {
            s.AddSynvroMetrics();
            s.AddSingleton<IBreachedPasswords>(BreachedPasswordList.Open(_list, wholeReadLimit: 0));
            s.AddSingleton<BreachedPasswordReport>();
            s.AddHostedService(sp => sp.GetRequiredService<BreachedPasswordReport>());
        }).Build();
        var registry = host.Services.GetRequiredService<PrometheusRegistry>();
        await host.StartAsync();

        for (var i = 0; i < 100 && !log.Lines.Any(l => l.Level == LogLevel.Error); i++)
        {
            await Task.Delay(100);
        }

        var error = Assert.Single(log.Lines, l => l.Level == LogLevel.Error);
        Assert.Contains("not in ascending order", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(lines[7003], error.Message, StringComparison.Ordinal);
        Assert.Matches("(?m)^synvro_passwords_breached_list_loaded 0\r?$", registry.Render());
        Assert.True(Failures(registry) >= 1);
        await host.StopAsync();
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-32")]
    public async Task Without_a_list_the_host_warns_at_start_and_a_check_that_fails_is_logged_and_counted()
    {
        var log = new Log();
        var builder = new HostBuilder().ConfigureLogging(l => l.AddProvider(log)).ConfigureServices(s =>
        {
            s.AddSynvroMetrics();
            s.AddUsersModule(new BreachedPasswordOptions(null));
        });
        // Only what the check itself needs is built and started: the rest of the module wants a database.
        using var host = builder.Build();
        var registry = host.Services.GetRequiredService<PrometheusRegistry>();
        var report = host.Services.GetRequiredService<BreachedPasswordReport>();
        await report.StartAsync(default);

        var warning = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("NOT checked", warning.Message, StringComparison.Ordinal);
        var before = Failures(registry);

        // As the module wires the policy, with a list that cannot be searched.
        var policy = ActivatorUtilities.CreateInstance<NewPasswordPolicy>(host.Services, new Broken());
        var refused = await policy.CheckAsync("a-perfectly-good-password", "ada@example.test", new Synvro.Modules.OrganizationTenancy.Contracts.OrganizationPasswordRules(12, 5, []), default);

        Assert.True(refused.IsFailure);
        Assert.Equal(before + 1, Failures(registry));
        var error = log.Lines.Last();
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Contains("the file cannot be read", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret detail", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("a-perfectly-good-password", error.Message, StringComparison.Ordinal);
        Assert.Contains(host.Services.GetServices<IHostedService>(), h => ReferenceEquals(h, report));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-17")]
    public async Task Without_a_list_the_breached_check_is_skipped_and_the_other_rules_apply_and_with_a_list_a_listed_password_is_refused()
    {
        const string Listed = "correct horse battery staple";
        var rules = new Synvro.Modules.OrganizationTenancy.Contracts.OrganizationPasswordRules(12, 5, []);
        // SHA-1 of the password above, as the list format wants it.
        await File.WriteAllTextAsync(_list, "ABF7AAD6438836DBE526AA231ABDE2D0EEF74D42:7\n");
        var without = new NewPasswordPolicy(new NoBreachedPasswords());
        var with = new NewPasswordPolicy(BreachedPasswordList.Open(_list));

        // No list: a password that would be listed passes; length and the username still refuse.
        Assert.True((await without.CheckAsync(Listed, "ada@example.test", rules, default)).IsSuccess);
        Assert.True((await without.CheckAsync("short", "ada@example.test", rules, default)).IsFailure);
        Assert.True((await without.CheckAsync("ada@example.test", "ada@example.test", rules, default)).IsFailure);

        // A loaded list: the same password is refused with the breached code, another one is not.
        var refused = await with.CheckAsync(Listed, "ada@example.test", rules, default);
        Assert.True(refused.IsFailure);
        Assert.Equal("user.password_breached", refused.Error.Code);
        Assert.True((await with.CheckAsync("a different long passphrase", "ada@example.test", rules, default)).IsSuccess);
    }
}
