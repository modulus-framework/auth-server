using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure;

/// <summary>
/// FR-RLM-009: ends the recoveries that nobody ends: out of time, or open on an organization that is not <c>Active</c>. The list is read in its own unit of work and each one ends
/// by its own command, in its own scope and transaction, so that a failure leaves the others untouched. Several instances are harmless: the command locks the row and checks again.
/// </summary>
public sealed partial class OwnerRecoveryExpiryJob(IServiceScopeFactory scopes, ILogger<OwnerRecoveryExpiryJob> logger)
{
    /// <returns>How many recoveries this run ended.</returns>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DueOwnerRecovery> due;
        await using (var listScope = scopes.CreateAsyncScope())
        {
            var unitOfWork = listScope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await unitOfWork.BeginAsync(cancellationToken);
            try
            {
                var now = listScope.ServiceProvider.GetRequiredService<IClock>().UtcNow;
                due = await listScope.ServiceProvider.GetRequiredService<IOwnerRecoveryRepository>().DueAsync(now, cancellationToken);
            }
            finally
            {
                await unitOfWork.RollbackAsync(cancellationToken);
            }
        }

        var ended = 0;
        foreach (var item in due)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new EventOrganizationContext(item.Organization));
                ICommand<OwnerRecoveryRef> command = item.OrganizationActive
                    ? new ExpireOwnerRecoveryCommand(item.Organization.Value, item.Id)
                    : new CloseInactiveOwnerRecoveryCommand(item.Organization.Value, item.Id);
                var result = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command, cancellationToken);
                if (result.IsSuccess)
                {
                    ended++;
                }
                else
                {
                    LogNotEnded(logger, item.Id, result.Error.Code);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One must not block the others; it is tried again on the next run.
                LogFailed(logger, item.Id, ex.GetType().Name);
            }
        }

        return ended;
    }

    [LoggerMessage(EventId = 50, Level = LogLevel.Information, Message = "Owner recovery {RecoveryId} was not ended: {Code}")]
    private static partial void LogNotEnded(ILogger logger, Guid recoveryId, string code);

    [LoggerMessage(EventId = 51, Level = LogLevel.Warning, Message = "Ending owner recovery {RecoveryId} failed: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, Guid recoveryId, string errorType);
}

/// <summary>Runs the job at start and then every minute; never throws into the host.</summary>
internal sealed partial class OwnerRecoveryExpiryService(OwnerRecoveryExpiryJob job, ILogger<OwnerRecoveryExpiryService> logger) : BackgroundService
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
            catch (OperationCanceledException)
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

    [LoggerMessage(EventId = 52, Level = LogLevel.Error, Message = "Owner recovery expiry run failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}

/// <summary>The actor of a process that serves no callers.</summary>
internal sealed class WorkerActor : ICurrentActor
{
    public EventActor Actor { get; } = new(ISystemCommand.SystemActorType, null);
}

internal sealed class WorkerCorrelation : ICorrelationContext
{
    public string Id { get; } = Guid.CreateVersion7().ToString("N");
}

public static class OwnerRecoveryExpiryExtensions
{
    /// <summary>
    /// For the worker host: the job, what its two commands need and nothing else of module 001. Requires <c>AddSynvroPersistence</c>. What a host has already registered (actor,
    /// clock, correlation) is kept; a host that registers none gets the system actor, so only a host without callers may rely on that.
    /// </summary>
    public static IServiceCollection AddOwnerRecoveryExpiryJob(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSynvroCommands();
        services.TryAddSingleton<IClock, SystemClock>();
        services.TryAddScoped<ICurrentActor, WorkerActor>();
        services.TryAddScoped<ICorrelationContext, WorkerCorrelation>();
        services.TryAddScoped<IOrganizationRepository, OrganizationRepository>();
        services.AddOwnerRecoveryEnding();
        services.TryAddSingleton<OwnerRecoveryExpiryJob>();
        services.AddHostedService<OwnerRecoveryExpiryService>();
        return services;
    }

    /// <summary>What ending a recovery needs, in whichever host does it.</summary>
    internal static void AddOwnerRecoveryEnding(this IServiceCollection services)
    {
        services.TryAddScoped<IOwnerRecoveryRepository, OwnerRecoveryRepository>();
        services.TryAddSingleton<IOwnerRecoveryParties, PostgresOwnerRecoveryParties>();
        services.TryAddScoped<ICommandHandler<ExpireOwnerRecoveryCommand, OwnerRecoveryRef>, ExpireOwnerRecoveryHandler>();
        services.TryAddScoped<ICommandHandler<CloseInactiveOwnerRecoveryCommand, OwnerRecoveryRef>, CloseInactiveOwnerRecoveryHandler>();
        services.TryAddScoped<ISecondAuditTrail<ExpireOwnerRecoveryCommand>, SystemRecoveryTrail>();
        services.TryAddScoped<ISecondAuditTrail<CloseInactiveOwnerRecoveryCommand>, SystemRecoveryTrail>();
    }
}
