using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>
/// FR-RLM-002, FR-KEY-001: when an organization is created, make its first signing and encryption keys (the maintenance pass creates a key only where none is Active, so it is safe to
/// repeat) and report the <c>keys</c> step. If OpenBao is down this throws and the dispatcher retries: the organization stays <c>Provisioning</c>, never Active without keys (AS-RLM-03).
/// </summary>
public sealed class KeysProvisioningConsumer(KeyService keys, IOrganizationEventPublisher publisher, IClock clock) : IIntegrationEventConsumer
{
    public string Consumer => "keys.provisioning";

    public string EventType => OrganizationEventTypes.Created;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? message.Data.Deserialize<OrganizationCreated>(JsonSerializerOptions.Web)?.OrganizationId ?? throw new InvalidOperationException("organization event without an organization");
        await keys.MaintainAsync(organization, cancellationToken);
        await publisher.PublishAsync(
            EventEnvelope.Create(OrganizationEventTypes.ProvisioningStepCompleted, new OrganizationId(organization), message.CorrelationId, new EventActor("system", null), new OrganizationProvisioningStepCompleted(organization, "keys"), clock),
            cancellationToken);
    }
}
