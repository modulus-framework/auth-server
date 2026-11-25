using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>
/// FR-RLM-002, FR-NTF-003: reports the <c>notifications-defaults</c> step of a new organization. The system templates are built in (<c>SystemTemplates</c>) and an organization with no email
/// settings of its own uses the platform SMTP server, so nothing is created per organization; the step is reported so the saga can see this module is ready.
/// </summary>
public sealed class NotificationsProvisioningConsumer(IOrganizationEventPublisher publisher, IClock clock) : IIntegrationEventConsumer
{
    public string Consumer => "notifications.provisioning";

    public string EventType => OrganizationEventTypes.Created;

    public Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException("organization event without an organization");
        return publisher.PublishAsync(
            EventEnvelope.Create(OrganizationEventTypes.ProvisioningStepCompleted, new OrganizationId(organization), message.CorrelationId, new EventActor("system", null), new OrganizationProvisioningStepCompleted(organization, "notifications-defaults"), clock),
            cancellationToken);
    }
}
