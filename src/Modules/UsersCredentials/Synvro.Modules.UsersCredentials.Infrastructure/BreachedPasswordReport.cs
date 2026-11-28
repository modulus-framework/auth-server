using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// What the operator is told about the breached-password check (AS-USR-17, AS-USR-32; owner decision 2026-11-28: internally only, never on the public health endpoint): at start, a warning
/// when there is no list; on the internal metrics port, whether one is loaded and how many checks could not be made. Alerts: <c>deploy/prometheus/password-alerts.yml</c>.
/// </summary>
public sealed partial class BreachedPasswordReport : IHostedService, IBreachedCheckFailures, IDisposable
{
    private static readonly Meter Meter = new("Synvro.Passwords");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("synvro.passwords.breached_check.failures.total", description: "Passwords refused because the breached-password list could not be searched");

    private readonly Meter _state = new("Synvro.Passwords.State");
    private readonly ILogger<BreachedPasswordReport> _logger;
    private readonly bool _loaded;

    public BreachedPasswordReport(IBreachedPasswords breached, ILogger<BreachedPasswordReport> logger)
    {
        _logger = logger;
        _loaded = breached is not NoBreachedPasswords;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _state.CreateObservableGauge("synvro.passwords.breached_list.loaded", () => _loaded ? 1L : 0L, unit: null, description: "1 when a breached-password list is loaded, 0 when the check is skipped");
        Failures.Add(0); // reported from the start, so that its alert and the check that metrics arrive can work
        if (_loaded)
        {
            LogLoaded(_logger);
        }
        else
        {
            LogMissing(_logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void CheckFailed(BreachedListUnavailableException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        Failures.Add(1);
        LogFailed(_logger, failure.Message);
    }

    public void Dispose() => _state.Dispose();

    [LoggerMessage(EventId = 90, Level = LogLevel.Information, Message = "A breached-password list is loaded: new passwords are checked against it")]
    private static partial void LogLoaded(ILogger logger);

    [LoggerMessage(EventId = 91, Level = LogLevel.Warning, Message = "No breached-password list is configured (Passwords:BreachedListPath): new passwords are NOT checked against passwords exposed in data breaches")]
    private static partial void LogMissing(ILogger logger);

    // The reason is one of the fixed phrases of the list: no password, hash or line.
    [LoggerMessage(EventId = 92, Level = LogLevel.Error, Message = "A new password was refused because the breached-password list could not be searched: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);
}
