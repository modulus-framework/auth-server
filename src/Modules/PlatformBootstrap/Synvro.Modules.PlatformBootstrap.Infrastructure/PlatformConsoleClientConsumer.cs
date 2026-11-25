using System.Text.Json;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

/// <summary>
/// FR-PLT-002, AS-PLT-04: when first-run setup completes, the Platform Organization gets its admin sign-in client, through which the first owner signs in to the admin API. No machine
/// credential is created and no client gets a role (there is no bootstrap client). Reporting <c>console-client</c> is what lets the Platform Organization become Active. Repeating it is safe.
/// </summary>
public sealed class PlatformConsoleClientConsumer(IAdminSignInClientPort clients, PlatformOptions options, IOrganizationEventPublisher publisher, IClock clock) : IIntegrationEventConsumer
{
    public string Consumer => "platform.console-client";

    public string EventType => PlatformEventTypes.SetupCompleted;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.Data.Deserialize<PlatformSetupCompleted>(JsonSerializerOptions.Web)?.PlatformOrganizationId ?? throw new InvalidOperationException("setup event without the platform organization");
        await clients.EnsureAsync(organization, options.AdminSignInRedirectUris ?? [], cancellationToken);
        await publisher.PublishAsync(
            EventEnvelope.Create(OrganizationEventTypes.ProvisioningStepCompleted, new OrganizationId(organization), message.CorrelationId, new EventActor("system", null), new OrganizationProvisioningStepCompleted(organization, "console-client"), clock),
            cancellationToken);
    }
}
