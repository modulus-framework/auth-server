using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>
/// FR-RLM-002, FR-AZ-002: reports the <c>rbac-defaults</c> step of a new organization. The built-in roles and their permissions are resolved from the catalogue in code
/// (<c>RoleSet.WithBuiltIns</c>), not copied into each organization, so a new organization has them already and there is nothing to seed; the step is reported so the saga can see this module is ready.
/// </summary>
public sealed class RbacDefaultsProvisioningConsumer(IOrganizationEventPublisher publisher, IClock clock) : IIntegrationEventConsumer
{
    public string Consumer => "authorization.provisioning";

    public string EventType => OrganizationEventTypes.Created;

    public Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException("organization event without an organization");
        return publisher.PublishAsync(
            EventEnvelope.Create(OrganizationEventTypes.ProvisioningStepCompleted, new OrganizationId(organization), message.CorrelationId, new EventActor("system", null), new OrganizationProvisioningStepCompleted(organization, "rbac-defaults"), clock),
            cancellationToken);
    }
}
