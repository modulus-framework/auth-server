using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// What the operator is told about the breached-password check (AS-USR-17, AS-USR-32; owner decision 2026-11-28: internally only, never on the public health endpoint): at start, a warning
/// when there is no list; on the internal metrics port, whether one is loaded and how many checks could not be made. Alerts: <c>deploy/prometheus/password-alerts.yml</c>. It also runs the
/// full check of a list too large to be read at start (AS-USR-53), and reports a list that fails it as not loaded.
/// </summary>
public sealed partial class BreachedPasswordReport : IHostedService, IBreachedCheckFailures, IDisposable
{
    private static readonly Meter Meter = new("Synvro.Passwords");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("synvro.passwords.breached_check.failures.total", description: "Passwords refused because the breached-password list could not be searched");

    private readonly Meter _state = new("Synvro.Passwords.State");
    private readonly ILogger<BreachedPasswordReport> _logger;
    private readonly BreachedPasswordList? _large;
    private readonly CancellationTokenSource _stopping = new();
    private Task _fullCheck = Task.CompletedTask;
    private volatile bool _loaded;

    public BreachedPasswordReport(IBreachedPasswords breached, ILogger<BreachedPasswordReport> logger)
    {
        _logger = logger;
        _loaded = breached is not NoBreachedPasswords;
        _large = breached is BreachedPasswordList { NeedsFullCheck: true } list ? list : null;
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

        if (_large is not null)
        {
            _fullCheck = CheckAllAsync(_large); // not awaited: the full list takes minutes, and sign-in does not need it
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _fullCheck.WaitAsync(cancellationToken);
    }

    private async Task CheckAllAsync(BreachedPasswordList list)
    {
        try
        {
            await list.CheckAllAsync(_stopping.Token);
            LogChecked(_logger);
        }
        catch (OperationCanceledException)
        {
            // Stopping: nothing is known about the rest of the file.
        }
        catch (BreachedListUnavailableException failure)
        {
            _loaded = false;
            Failures.Add(1);
            LogUnsound(_logger, failure.Message);
        }
    }

    public void CheckFailed(BreachedListUnavailableException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        Failures.Add(1);
        LogFailed(_logger, failure.Message);
    }

    public void Dispose()
    {
        _stopping.Dispose();
        _state.Dispose();
    }

    [LoggerMessage(EventId = 90, Level = LogLevel.Information, Message = "A breached-password list is loaded: new passwords are checked against it")]
    private static partial void LogLoaded(ILogger logger);

    [LoggerMessage(EventId = 91, Level = LogLevel.Warning, Message = "No breached-password list is configured (Passwords:BreachedListPath): new passwords are NOT checked against passwords exposed in data breaches")]
    private static partial void LogMissing(ILogger logger);

    // The reason is one of the fixed phrases of the list: no password, hash or line.
    [LoggerMessage(EventId = 92, Level = LogLevel.Error, Message = "A new password was refused because the breached-password list could not be searched: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 93, Level = LogLevel.Error, Message = "The breached-password list failed the check of the whole file: new passwords are refused until it is repaired and this instance restarted. {Reason}")]
    private static partial void LogUnsound(ILogger logger, string reason);

    [LoggerMessage(EventId = 94, Level = LogLevel.Information, Message = "The whole breached-password list has been checked")]
    private static partial void LogChecked(ILogger logger);
}
