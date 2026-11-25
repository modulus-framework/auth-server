using System.Text.Json;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.OrganizationTenancy.Application.Provisioning;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Provisioning;

/// <summary>
/// FR-RLM-002: the saga's inbox. Another module publishes <c>organization.provisioning_step_completed</c> when its step is done; this runs the system command that records it, and activates the
/// organization when every step is done. Reporting a step twice changes nothing, so a redelivery is safe. A failure throws, so the dispatcher retries.
/// </summary>
public sealed class ProvisioningStepConsumer(ICommandBus bus) : IIntegrationEventConsumer
{
    public string Consumer => "organizations.provisioning-steps";

    public string EventType => OrganizationEventTypes.ProvisioningStepCompleted;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var step = message.Data.Deserialize<OrganizationProvisioningStepCompleted>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException("provisioning step event without data");
        var result = await bus.SendAsync(new CompleteProvisioningStepCommand(step.OrganizationId, step.Step), cancellationToken);
        if (result.IsFailure)
        {
            throw new InvalidOperationException("provisioning step refused: " + result.Error.Code);
        }
    }
}
