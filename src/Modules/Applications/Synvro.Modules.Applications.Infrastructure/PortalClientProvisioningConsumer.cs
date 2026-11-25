using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>
/// FR-RLM-002 (<c>console-client</c> step), ADR-007: when an organization is created, give it the confidential first-party client of its Account Portal and keep the secret in the vault at
/// <c>organizations/{id}/account-portal-client</c> (never shown, logged or put in an event), then report the step. The Platform Organization is skipped: its step is reported by the
/// bootstrap client of module 002. If the vault is down this throws and the dispatcher retries; the organization stays <c>Provisioning</c>.
/// </summary>
public sealed class PortalClientProvisioningConsumer(IPortalClientPort clients, ISecretVault vault, IOrganizationEventPublisher publisher, IClock clock) : IIntegrationEventConsumer
{
    public const string ClientName = "Account Portal";

    public const string PlatformSlug = "platform";

    public string Consumer => "applications.portal-client";

    public string EventType => OrganizationEventTypes.Created;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var created = message.Data.Deserialize<OrganizationCreated>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException("organization event without data");
        if (created.Slug == PlatformSlug)
        {
            return;
        }

        var organization = created.OrganizationId;
        var redirect = $"https://{created.PrimaryHostname}/account/callback";
        await clients.EnsurePortalClientAsync(
            organization,
            ClientName,
            [redirect],
            (clientId, secret, ct) => vault.PutAsync($"organizations/{organization}/account-portal-client", new Dictionary<string, string> { ["client_id"] = clientId, ["client_secret"] = secret }, ct),
            cancellationToken);
        await publisher.PublishAsync(
            EventEnvelope.Create(OrganizationEventTypes.ProvisioningStepCompleted, new OrganizationId(organization), message.CorrelationId, new EventActor("system", null), new OrganizationProvisioningStepCompleted(organization, "console-client"), clock),
            cancellationToken);
    }
}

public static class PortalClientProvisioningExtensions
{
    /// <summary>Registers the tenant <c>console-client</c> reporter. Needs <c>AddApplicationsModule</c> and an <see cref="ISecretVault"/> (module 006 registers the OpenBao one).</summary>
    public static IServiceCollection AddPortalClientProvisioning(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IPortalClientPort, PortalClientPort>();
        services.AddScoped<IIntegrationEventConsumer, PortalClientProvisioningConsumer>();
        return services;
    }
}
