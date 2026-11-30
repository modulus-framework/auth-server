using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure;

/// <summary>
/// <c>Organizations:Erasure:Enabled</c> and <c>Database:EraserConnectionString</c> (FR-RLM-010). Erasure is off unless the operator switches it on. The connection string holds a password:
/// never logged or put in a message.
/// </summary>
public sealed record ErasureSettings(bool Enabled, string? EraserConnectionString)
{
    public const string EnabledSetting = "Organizations:Erasure:Enabled";

    public const string EraserSetting = "Database:EraserConnectionString";

    public override string ToString() => $"ErasureSettings {{ Enabled = {Enabled} }}";
}

/// <summary>What one run did. <paramref name="Overdue"/> and <paramref name="Stalled"/> are what is left when it ends.</summary>
public sealed record ErasureRun(int Started, int Completed, int WaitingForOperator, int Failed, int Overdue, int Stalled);

/// <summary>What the Worker reports about erasure, for the alerts in <c>deploy/prometheus/erasure-alerts.yml</c>. No labels: organization ids belong in the log. A gauge is absent until known.</summary>
public sealed class ErasureMetrics : IDisposable
{
    private readonly Meter _meter = new("Synvro.Erasure");
    private readonly Counter<long> _failures;
    private long? _overdue;
    private long? _stalled;
    private long? _waiting;
    private long? _ranAt;
    private long? _released;

    public ErasureMetrics()
    {
        Gauge("synvro.erasure.organizations.overdue", "Organizations past their grace period that are not yet erased, held ones included", () => _overdue);
        Gauge("synvro.erasure.organizations.stalled", "Erasures not complete 24 hours after their start", () => _stalled);
        Gauge("synvro.erasure.organizations.waiting_for_operator", "Erasures waiting for the operator to destroy the secrets and keys", () => _waiting);
        Gauge("synvro.erasure.holds.released_recently", "Organizations whose legal hold was released in the last 7 days; nothing of theirs is erased until those have passed", () => _released);
        Gauge("synvro.erasure.run.last_success.timestamp.seconds", "When a run last went through every organization due, whatever became of each", () => _ranAt);
        _failures = _meter.CreateCounter<long>("synvro.erasure.failures.total", description: "Attempts to start, advance or complete an erasure that failed");
        _failures.Add(0);
    }

    public void Counted(int overdue, int stalled)
    {
        lock (_meter)
        {
            _overdue = overdue;
            _stalled = stalled;
        }
    }

    public void Ran(int? waitingForOperator, DateTimeOffset at)
    {
        lock (_meter)
        {
            _waiting = waitingForOperator;
            _ranAt = at.ToUnixTimeSeconds();
        }
    }

    public void Released(int recently)
    {
        lock (_meter)
        {
            _released = recently;
        }
    }

    public void Failed() => _failures.Add(1);

    private void Gauge(string name, string description, Func<long?> value) =>
        _meter.CreateObservableGauge(
            name,
            () =>
            {
                lock (_meter)
                {
                    return value() is { } known ? new[] { new Measurement<long>(known) } : [];
                }
            },
            unit: null,
            description);

    public void Dispose() => _meter.Dispose();
}

/// <summary>The part of the job that exists only where erasure is switched on: the eraser's connection, which only it holds, and the steps.</summary>
public sealed class ErasureEngine : IAsyncDisposable, IDisposable
{
    private readonly NpgsqlDataSource _eraser;
    private readonly IOrganizationErasureStep[] _data;
    private readonly IOrganizationErasureStep _keyRecords;
    private readonly ErasureStepRunner _runner;

    public ErasureEngine(string connectionString, IReadOnlyList<IOrganizationErasureStep> steps, IClock clock)
    {
        _eraser = NpgsqlDataSource.Create(connectionString);
        _data = [.. ErasureStepNames.Data.Select(name => steps.Single(s => s.Name == name))];
        _keyRecords = steps.Single(s => s.Name == ErasureStepNames.KeyRecords);
        _runner = new ErasureStepRunner(_eraser, clock);
        Verifier = new ErasureFinalCheck(_eraser, steps);
    }

    public ErasureFinalCheck Verifier { get; }

    /// <summary>Throws unless the connection works and signs in as <c>synvro_eraser</c> itself, whose rights the database limits to organizations whose erasure has started.</summary>
    public async Task RequireEraserAsync(CancellationToken cancellationToken)
    {
        await using var command = _eraser.CreateCommand("SELECT current_user::text, organizations.erasure_started(@o)");
        command.Parameters.AddWithValue("o", Guid.Empty);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.GetString(0) != "synvro_eraser")
        {
            throw new InvalidOperationException($"Setting '{ErasureSettings.EraserSetting}' must sign in as synvro_eraser. Nothing was started.");
        }
    }

    /// <summary>The point of no return (FR-RLM-013): only this identity may take it, and the database records it. Null when the organization may not start now.</summary>
    public async Task<DateTimeOffset?> StartAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = _eraser.CreateCommand("SELECT organizations.start_erasure(@o)");
        command.Parameters.AddWithValue("o", organizationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(0);
    }

    public enum Progress
    {
        /// <summary>A data step waits, for example for the web host to settle pending events.</summary>
        Waiting,
        WaitingForOperator,
        ReadyToComplete,
    }

    /// <summary>Runs what the Worker can run of a started erasure. A data step that fails does not stop the others; the first failure is thrown once they have had their turn.</summary>
    public async Task<Progress> AdvanceAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var done = true;
        Exception? failure = null;
        foreach (var step in _data)
        {
            try
            {
                done &= (await _runner.RunAsync(step, organizationId, cancellationToken)).Completed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure ??= new InvalidOperationException($"The step '{step.Name}' failed ({(ex as PostgresException)?.SqlState ?? ex.GetType().Name}).", ex);
            }
        }

        if (failure is not null)
        {
            throw failure;
        }

        if (!done)
        {
            return Progress.Waiting;
        }

        await using (var connection = await _eraser.OpenConnectionAsync(cancellationToken))
        {
            var destroyed = await ErasureStepRecords.InTransactionAsync(connection, organizationId, async tx =>
                await ErasureStepRecords.ReadAsync(tx, ErasureStepNames.Secrets, organizationId, cancellationToken) is { Completed: true }
                && await ErasureStepRecords.ReadAsync(tx, ErasureStepNames.Keys, organizationId, cancellationToken) is { Completed: true }, cancellationToken);
            if (!destroyed)
            {
                return Progress.WaitingForOperator;
            }
        }

        return (await _runner.RunAsync(_keyRecords, organizationId, cancellationToken)).Completed ? Progress.ReadyToComplete : Progress.Waiting;
    }

    public ValueTask DisposeAsync() => _eraser.DisposeAsync();

    public void Dispose() => _eraser.Dispose();
}

/// <summary>
/// FR-RLM-010: the Worker's erasure job. While erasure is off it only counts. While it is on, it first makes sure of the eraser's connection, because a start cannot be undone, and then,
/// one organization at a time: starts those due and not held, runs their steps, waits for the operator, and completes. A failure is logged and counted and holds up no other
/// organization; the next run tries again. Several instances are harmless: steps repeat, and starting and completing lock the organization's row.
/// </summary>
public sealed partial class OrganizationErasureJob(IServiceScopeFactory scopes, ErasureMetrics metrics, IClock clock, ILogger<OrganizationErasureJob> logger, ErasureEngine? engine = null)
{
    private static readonly TimeSpan StalledAfter = TimeSpan.FromHours(24);

    public async Task<ErasureRun> RunAsync(CancellationToken cancellationToken)
    {
        var candidates = await ListAsync(cancellationToken);
        var open = candidates.ToDictionary(c => c.Id, c => c.StartedAt);
        Count(open); // before anything that can fail, so that what is overdue is always reported
        metrics.Released(await ReadAsync(r => r.RecentHoldReleasesAsync(cancellationToken), cancellationToken));
        int started = 0, completed = 0, waiting = 0, failed = 0;
        if (engine is not null)
        {
            await engine.RequireEraserAsync(cancellationToken);
            foreach (var candidate in candidates.Where(c => c.StartedAt is not null || !c.Held))
            {
                try
                {
                    if (candidate.StartedAt is null)
                    {
                        if (await engine.StartAsync(candidate.Id, cancellationToken) is not { } startedAt)
                        {
                            // Held, released or restored since the list was read.
                            LogNotStarted(logger, candidate.Id);
                            continue;
                        }

                        open[candidate.Id] = startedAt;
                        started++;
                    }

                    var progress = await engine.AdvanceAsync(candidate.Id, cancellationToken);
                    if (progress == ErasureEngine.Progress.WaitingForOperator)
                    {
                        waiting++;
                        LogWaitingForOperator(logger, candidate.Id);
                    }
                    else if (progress == ErasureEngine.Progress.ReadyToComplete)
                    {
                        var completion = await SendAsync(new CompleteErasureCommand(candidate.Id), cancellationToken);
                        if (completion.IsSuccess)
                        {
                            open.Remove(candidate.Id);
                            completed++;
                        }
                        else
                        {
                            failed++;
                            metrics.Failed();
                            // The message names steps and tables, never data.
                            LogNotCompleted(logger, candidate.Id, completion.Error.Code, completion.Error.Message);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    metrics.Failed();
                    // The engine's own message names the step and a code. Any other message could quote data: only its type is logged.
                    LogFailed(logger, candidate.Id, ex is InvalidOperationException { InnerException: not null } ? ex.Message : ex.GetType().Name);
                }
            }
        }

        var (overdue, stalled) = Count(open);
        metrics.Ran(engine is null ? null : waiting, clock.UtcNow);
        return new ErasureRun(started, completed, waiting, failed, overdue, stalled);
    }

    private (int Overdue, int Stalled) Count(Dictionary<Guid, DateTimeOffset?> open)
    {
        var limit = clock.UtcNow - StalledAfter;
        var stalled = open.Values.Count(startedAt => startedAt <= limit);
        metrics.Counted(open.Count, stalled);
        return (open.Count, stalled);
    }

    private Task<IReadOnlyList<ErasureCandidate>> ListAsync(CancellationToken cancellationToken) =>
        ReadAsync(r => r.ErasureCandidatesAsync(clock.UtcNow, cancellationToken), cancellationToken);

    private async Task<T> ReadAsync<T>(Func<IOrganizationRepository, Task<T>> read, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await read(scope.ServiceProvider.GetRequiredService<IOrganizationRepository>());
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private async Task<Result<T>> SendAsync<T>(ICommand<T> command, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command, cancellationToken);
    }

    [LoggerMessage(EventId = 80, Level = LogLevel.Information, Message = "The erasure of organization {OrganizationId} was not started: the database does not allow it now")]
    private static partial void LogNotStarted(ILogger logger, Guid organizationId);

    [LoggerMessage(EventId = 81, Level = LogLevel.Information, Message = "The erasure of organization {OrganizationId} waits for the operator: run erase-secrets {OrganizationId}")]
    private static partial void LogWaitingForOperator(ILogger logger, Guid organizationId);

    [LoggerMessage(EventId = 82, Level = LogLevel.Warning, Message = "The erasure of organization {OrganizationId} was not completed: {Code}. {Detail}")]
    private static partial void LogNotCompleted(ILogger logger, Guid organizationId, string code, string detail);

    [LoggerMessage(EventId = 83, Level = LogLevel.Warning, Message = "The erasure of organization {OrganizationId} failed and is tried again: {Error}")]
    private static partial void LogFailed(ILogger logger, Guid organizationId, string error);
}

/// <summary>Runs the job at start and then every minute; never throws into the host.</summary>
internal sealed partial class OrganizationErasureService(OrganizationErasureJob job, ILogger<OrganizationErasureService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await job.RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogRunFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 84, Level = LogLevel.Error, Message = "Erasure run failed: {ErrorType}. Check Database:EraserConnectionString if erasure is switched on")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}

public static class OrganizationErasureExtensions
{
    /// <summary>
    /// For the worker host only. Requires <c>AddSynvroPersistence</c>. The job is registered whether erasure is on or off, so that overdue and stalled erasures are always reported; the
    /// command that starts an erasure, the one that completes it and the eraser's connection exist only where it is on.
    /// </summary>
    /// <param name="steps">Every module's data step and the key records.</param>
    public static IServiceCollection AddOrganizationErasureJob(this IServiceCollection services, ErasureSettings settings, IReadOnlyList<IOrganizationErasureStep> steps)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(steps);
        services.AddSynvroCommands();
        services.TryAddSingleton<IClock, SystemClock>();
        services.TryAddScoped<ICurrentActor, WorkerActor>();
        services.TryAddScoped<ICorrelationContext, WorkerCorrelation>();
        services.TryAddScoped<IOrganizationRepository, OrganizationRepository>();
        services.AddSingleton<ErasureMetrics>();
        if (settings.Enabled)
        {
            if (string.IsNullOrWhiteSpace(settings.EraserConnectionString))
            {
                throw new InvalidOperationException($"Setting '{ErasureSettings.EraserSetting}' is required when '{ErasureSettings.EnabledSetting}' is true.");
            }

            var expected = ErasureStepNames.Data.Append(ErasureStepNames.KeyRecords).Order(StringComparer.Ordinal).ToList();
            var given = steps.Select(s => s.Name).Order(StringComparer.Ordinal).ToList();
            if (!expected.SequenceEqual(given))
            {
                throw new InvalidOperationException($"Erasure needs exactly the steps {string.Join(", ", expected)}; this host has {string.Join(", ", given)}.");
            }

            services.AddSingleton(sp => new ErasureEngine(settings.EraserConnectionString, steps, sp.GetRequiredService<IClock>()));
            services.AddSingleton<IErasureVerifier>(sp => sp.GetRequiredService<ErasureEngine>().Verifier);
            services.TryAddSingleton(new OrganizationLifecycleOptions());
            services.TryAddSingleton<IOrganizationDirectory, PostgresOrganizationDirectory>();
            services.TryAddSingleton<OrganizationResolver>();
            services.AddScoped<ICommandHandler<CompleteErasureCommand, ErasureCompletion>, CompleteErasureHandler>();
        }

        services.AddSingleton<OrganizationErasureJob>();
        services.AddHostedService<OrganizationErasureService>();
        return services;
    }
}
