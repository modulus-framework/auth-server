using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Application;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Interim decision log: one structured log event per denial (ids only, no payloads). The persisted, partitioned decision log arrives with the audit module (015).</summary>
public sealed partial class StructuredLogDecisionLog(ILogger<StructuredLogDecisionLog> logger) : IDecisionLog
{
    public Task RecordDenyAsync(string permission, Guid organizationId, EventActor actor, CancellationToken cancellationToken)
    {
        LogDenied(logger, permission, organizationId, actor.Type, actor.Id);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "authz.decision_denied permission={Permission} organization={OrganizationId} actor_type={ActorType} actor={ActorId}")]
    private static partial void LogDenied(ILogger logger, string permission, Guid organizationId, string actorType, Guid? actorId);
}
