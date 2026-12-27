using System.Text.Json;
using System.Text.Json.Nodes;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.ManagementApi.Application;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary>Turns an event a webhook can subscribe to into deliveries (FR-API-005). One instance per event type.</summary>
public sealed class WebhookFanOut(string eventType, PostgresWebhookSendStore queue) : IIntegrationEventConsumer
{
    public string Consumer => "webhooks.fanout";

    public string EventType => eventType;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.OrganizationId is not { } organization)
        {
            return;
        }

        // The outbox writes .NET property names; a receiver gets camelCase, like the rest of the envelope. Ids, states and field names leave the system;
        // a reason an administrator typed does not (Constitution IV).
        var data = new JsonObject();
        if (message.Data.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in message.Data.EnumerateObject())
            {
                if (!property.Name.Equals("reason", StringComparison.OrdinalIgnoreCase))
                {
                    data[JsonNamingPolicy.CamelCase.ConvertName(property.Name)] = JsonNode.Parse(property.Value.GetRawText());
                }
            }
        }

        var envelope = new WebhookEnvelope(message.Id, message.Type, message.OccurredAt, organization, message.CorrelationId, new WebhookActor(message.Actor.Type, message.Actor.Id),
            JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
        await queue.EnqueueAsync(organization, message.Id, message.Type, JsonSerializer.Serialize(envelope, JsonSerializerOptions.Web), DateTimeOffset.UtcNow, cancellationToken);
    }
}
