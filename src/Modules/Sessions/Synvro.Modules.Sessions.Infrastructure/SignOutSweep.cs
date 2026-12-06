using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Sessions.Infrastructure;

/// <summary>
/// The list of organizations whose "sign out everyone" has not been swept (FR-SES-013, AS-SES-28). A row of <c>sessions.organization_sign_outs</c> is pending while <c>swept_through</c> is null or older than
/// <c>valid_from</c>, so a sign-out made while a sweep runs stays pending. Each call is its own transaction with <c>app.organization_id</c> set (row-level security applies).
/// </summary>
public sealed class SignOutBacklog(NpgsqlDataSource dataSource)
{
    /// <summary>The sign-out time still to be swept, or null.</summary>
    public async Task<DateTimeOffset?> PendingAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT valid_from FROM sessions.organization_sign_outs WHERE organization_id = @org AND (swept_through IS NULL OR swept_through < valid_from)", connection, transaction);
        cmd.Parameters.AddWithValue("org", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? reader.GetFieldValue<DateTimeOffset>(0) : null;
    }

    /// <summary>Records that everything signed in at or before <paramref name="through"/> has been swept. Never moves backwards.</summary>
    public async Task MarkSweptAsync(Guid organizationId, DateTimeOffset through, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("UPDATE sessions.organization_sign_outs SET swept_through = GREATEST(swept_through, @through) WHERE organization_id = @org", connection, transaction);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("through", through);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task SetOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var setup = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, transaction);
        setup.Parameters.AddWithValue("org", organizationId.ToString());
        await setup.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>One run: organizations swept, organizations that failed, and the oldest sign-out still pending afterwards (null when none).</summary>
public sealed record SignOutSweepRun(int Organizations, int Failed, DateTimeOffset? OldestPending);

internal static class SignOutSweepMetrics
{
    public static readonly Meter Meter = new("Synvro.Sessions.SignOutSweep");
    public static readonly Counter<long> Swept = Meter.CreateCounter<long>("synvro.sessions.signout_sweep.families.total", description: "Token families revoked by the sign-out sweep");
    public static readonly Counter<long> Runs = Meter.CreateCounter<long>("synvro.sessions.signout_sweep.runs.total", description: "Sign-out sweep runs by outcome (completed, skipped, failed)");
    public static readonly Counter<long> OrganizationFailures = Meter.CreateCounter<long>("synvro.sessions.signout_sweep.organization_failures.total", description: "Organizations whose sweep failed");
    private static long _oldestPendingUnix;

    static SignOutSweepMetrics()
    {
        Meter.CreateObservableGauge("synvro.sessions.signout_sweep.oldest_pending_age.seconds", () => _oldestPendingUnix == 0 ? 0 : Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _oldestPendingUnix), "s", "Age of the oldest sign-out of everyone not yet swept (0 when none)");
    }

    public static void OldestPending(DateTimeOffset? at) => Interlocked.Exchange(ref _oldestPendingUnix, at?.ToUnixTimeSeconds() ?? 0);
}

/// <summary>
/// The Worker's sweep after a sign-out of everyone (FR-SES-013, AS-SES-28 to AS-SES-31). The request has set the gate (nothing signed in before it is accepted) and queued the back-channel logouts; this ends the
/// token families of people's sessions. A PostgreSQL advisory lock lets one instance sweep at a time. A failure in one organization leaves it pending and does not stop the others.
/// </summary>
public sealed partial class SignOutSweepRunner(NpgsqlDataSource dataSource, IOrganizationLister organizations, SignOutBacklog queue, IOrganizationTokenSweep sweep, ILogger<SignOutSweepRunner> logger)
{
    public const long LockKey = 0x5359_4E56_534F_0001;

    /// <returns>The run, or null when another instance holds the lock.</returns>
    public async Task<SignOutSweepRun?> RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var attempt = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection))
        {
            attempt.Parameters.AddWithValue("key", LockKey);
            if (!(bool)(await attempt.ExecuteScalarAsync(cancellationToken))!)
            {
                SignOutSweepMetrics.Runs.Add(1, new KeyValuePair<string, object?>("outcome", "skipped"));
                return null;
            }
        }

        try
        {
            int swept = 0, failed = 0;
            DateTimeOffset? oldest = null;
            foreach (var organization in await organizations.ListIdsAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                DateTimeOffset? pending = null;
                try
                {
                    if (await queue.PendingAsync(organization, cancellationToken) is not { } seen)
                    {
                        continue;
                    }

                    pending = seen;
                    var families = await sweep.SweepPersonsAsync(organization, cancellationToken);
                    await queue.MarkSweptAsync(organization, seen, cancellationToken);
                    swept++;
                    SignOutSweepMetrics.Swept.Add(families);
                    LogSwept(logger, organization, families);
                    pending = await queue.PendingAsync(organization, cancellationToken); // a sign-out that came in meanwhile is still pending
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    SignOutSweepMetrics.OrganizationFailures.Add(1);
                    LogFailed(logger, organization, ex.GetType().Name);
                }

                if (pending is { } still && (oldest is null || still < oldest))
                {
                    oldest = still;
                }
            }

            SignOutSweepMetrics.OldestPending(oldest);
            SignOutSweepMetrics.Runs.Add(1, new KeyValuePair<string, object?>("outcome", failed == 0 ? "completed" : "failed"));
            return new SignOutSweepRun(swept, failed, oldest);
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
            release.Parameters.AddWithValue("key", LockKey);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Sign-out sweep finished organization {OrganizationId}: {Families} token families revoked")]
    private static partial void LogSwept(ILogger logger, Guid organizationId, int families);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Sign-out sweep failed for organization {OrganizationId}: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, Guid organizationId, string errorType);
}

/// <summary>Runs the sweep every <c>Sessions:SignOutSweep:IntervalSeconds</c> (15 by default); never throws into the host.</summary>
internal sealed partial class SignOutSweepService(SignOutSweepRunner runner, TimeSpan interval, ILogger<SignOutSweepService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await runner.RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                SignOutSweepMetrics.Runs.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));
                LogRunFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "Sign-out sweep run failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}

public static class SignOutSweepExtensions
{
    /// <summary>Registers the sweep job for the Worker. Needs <c>NpgsqlDataSource</c>, an <see cref="IOrganizationLister"/> and an <see cref="IOrganizationTokenSweep"/>.</summary>
    public static IServiceCollection AddSignOutSweepJob(this IServiceCollection services, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<SignOutBacklog>();
        services.AddSingleton<SignOutSweepRunner>();
        services.AddHostedService(sp => new SignOutSweepService(sp.GetRequiredService<SignOutSweepRunner>(), interval ?? TimeSpan.FromSeconds(15), sp.GetRequiredService<ILogger<SignOutSweepService>>()));
        return services;
    }
}
