using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

/// <summary>
/// FR-PLT-002, AS-PLT-04 (bootstrap form): when first-run setup completes, the Platform Organization gets one admin client, because until one exists no person or program can call the admin
/// API. It is an <c>m2m</c> client with scope <c>admin</c> holding the built-in <c>organization-owner</c> role of the Platform Organization (never a platform role, and it can never satisfy
/// step-up). Its secret is printed once on the console like the setup token, kept only as a hash, and is meant to be used to set up the real Identity Console client and then rotated.
/// This stands in for the console client: reporting <c>console-client</c> is what lets the Platform Organization become Active. Repeating it is safe; a repeat creates no second client and
/// cannot show the secret again.
/// </summary>
public sealed class PlatformConsoleClientConsumer(IBootstrapClientPort clients, IBootstrapRolePort roles, IOrganizationEventPublisher publisher, IClock clock, IBootstrapSecretSink sink) : IIntegrationEventConsumer
{
    public const string ClientName = "Synvro bootstrap admin";

    public string Consumer => "platform.console-client";

    public string EventType => PlatformEventTypes.SetupCompleted;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.Data.Deserialize<PlatformSetupCompleted>(JsonSerializerOptions.Web)?.PlatformOrganizationId ?? throw new InvalidOperationException("setup event without the platform organization");
        var client = await clients.EnsureAdminClientAsync(organization, ClientName, cancellationToken);

        // Shown at once, before any later step can fail: a retry would find the client and could not show the secret again.
        if (client.ClientSecret is not null)
        {
            await sink.ShowOnceAsync(client.ClientId, client.ClientSecret, cancellationToken);
        }

        await roles.AssignClientRoleAsync(organization, client.ApplicationId, "organization-owner", cancellationToken);
        await publisher.PublishAsync(
            EventEnvelope.Create(OrganizationEventTypes.ProvisioningStepCompleted, new OrganizationId(organization), message.CorrelationId, new EventActor("system", null), new OrganizationProvisioningStepCompleted(organization, "console-client"), clock),
            cancellationToken);
    }
}

/// <summary>Where the bootstrap client's secret is shown, once. Never a logger: logs are kept and shipped.</summary>
public interface IBootstrapSecretSink
{
    Task ShowOnceAsync(string clientId, string clientSecret, CancellationToken cancellationToken);
}

/// <summary>The default: the process console, like the setup token.</summary>
public sealed class ConsoleBootstrapSecretSink : IBootstrapSecretSink
{
    public Task ShowOnceAsync(string clientId, string clientSecret, CancellationToken cancellationToken) =>
        Console.Error.WriteLineAsync($"[synvro] BOOTSTRAP ADMIN CLIENT (shown once; keep it safe, then create the console client and rotate it): client_id={clientId} client_secret={clientSecret} scope=admin");
}
