using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Infrastructure.Stores;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// FR-AUT-004, AS-USR-54: account deletion runs in the Worker, which has no signing key. It records which sessions were still alive; this, in the web host, signs their logout tokens and queues
/// them for the Worker's delivery. An organization that is not Active waits.
/// </summary>
public sealed partial class DeletionLogoutSigner(IServiceScopeFactory scopes, IOrganizationLister organizations, IOrganizationIssuers issuers, ILogger<DeletionLogoutSigner> logger)
{
    /// <summary>One run over every organization; returns how many notices were queued or had no endpoint to go to.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var done = 0;
        foreach (var organizationId in await organizations.ListIdsAsync(cancellationToken))
        {
            try
            {
                if (await issuers.FindActiveAsync(organizationId, cancellationToken) is not { } issuer)
                {
                    continue;
                }

                await using var scope = scopes.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new TargetOrganization(new OrganizationId(organizationId), issuer));
                done += await scope.ServiceProvider.GetRequiredService<SessionTokenRevoker>().SignPendingLogoutsAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, organizationId, ex.GetType().Name); // the rows stay, for the next run
            }
        }

        return done;
    }

    internal void RunFailed(Exception failure) => LogRunFailed(logger, failure.GetType().Name);

    [LoggerMessage(EventId = 32, Level = LogLevel.Warning, Message = "The pending logout run failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);

    [LoggerMessage(EventId = 31, Level = LogLevel.Warning, Message = "Could not sign the pending logouts of organization {OrganizationId}: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, Guid organizationId, string errorType);
}

internal sealed class DeletionLogoutSchedule(DeletionLogoutSigner signer) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await signer.RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                signer.RunFailed(ex);
            }
        }
    }
}
