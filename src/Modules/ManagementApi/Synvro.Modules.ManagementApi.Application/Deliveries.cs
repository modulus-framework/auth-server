using System.Text.Json;
using System.Text.Json.Serialization;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.ManagementApi.Application;

/// <summary>One delivery of one event to one webhook, as the API shows it.</summary>
public sealed record WebhookDeliveryDto(Guid Id, Guid EventId, string Status, int Attempts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? NextAttemptAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastError);

public sealed record WebhookDeliveryPage(IReadOnlyList<WebhookDeliveryDto> Items, string? NextCursor);

/// <summary>What a receiver is sent (contracts.md, the event envelope).</summary>
public sealed record WebhookActor(string Type, Guid? Id);

public sealed record WebhookEnvelope(Guid Id, string Type, DateTimeOffset OccurredAt, Guid OrganizationId, string CorrelationId, WebhookActor Actor, JsonElement Data);

/// <summary>Deliveries inside a command's unit of work.</summary>
public interface IWebhookDeliveryStore
{
    Task AddAsync(Guid organizationId, Guid webhookId, Guid deliveryId, WebhookEnvelope envelope, CancellationToken cancellationToken);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<WebhookDeliveryDto>> ListAsync(Guid webhookId, int limit, Guid? before, CancellationToken cancellationToken);

    /// <summary>The delivery, locked, and whether its body is still kept.</summary>
    Task<(WebhookDeliveryDto Delivery, bool HasPayload)?> FindForReplayAsync(Guid webhookId, Guid deliveryId, CancellationToken cancellationToken);

    /// <summary>Queued again at <paramref name="now"/>, with no attempts counted.</summary>
    Task<WebhookDeliveryDto> RequeueAsync(Guid deliveryId, DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed record TestWebhookCommand(Guid Id) : ICommand<WebhookDeliveryDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<WebhookDeliveryDto>
{
    string IPermissionGuarded.Permission => "webhook.manage";

    string IAuditedCommand.AuditAction => "webhook.test";

    AuditDetails IAuditedCommand<WebhookDeliveryDto>.Audit(WebhookDeliveryDto response, OrganizationId? organization) => AuditDetails.On("webhook", Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("webhook", Id);
}

public sealed class TestWebhookHandler(IWebhookStore webhooks, IWebhookDeliveryStore deliveries, IOrganizationContextAccessor context, ICurrentActor actor, ICorrelationContext correlation, IClock clock)
    : ICommandHandler<TestWebhookCommand, WebhookDeliveryDto>
{
    /// <summary>Not one a webhook subscribes to: it is only ever asked for.</summary>
    public const string EventType = "webhook.test";

    public async Task<Result<WebhookDeliveryDto>> HandleAsync(TestWebhookCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await webhooks.FindAsync(command.Id, forUpdate: false, cancellationToken) is not { } webhook)
        {
            return Result.Failure<WebhookDeliveryDto>(WebhookErrors.NotFound);
        }

        if (!webhook.Enabled)
        {
            return Result.Failure<WebhookDeliveryDto>(Error.Conflict("webhook.disabled", "Enable the webhook first."));
        }

        var organization = WebhookErrors.Organization(context);
        var eventId = Guid.CreateVersion7();
        var deliveryId = Guid.CreateVersion7();
        var now = clock.UtcNow;
        var envelope = new WebhookEnvelope(eventId, EventType, now, organization, correlation.Id, new WebhookActor(actor.Actor.Type, actor.Actor.Id),
            JsonSerializer.SerializeToElement(new { webhookId = webhook.Id }, JsonSerializerOptions.Web));
        await deliveries.AddAsync(organization, webhook.Id, deliveryId, envelope, cancellationToken);
        return Result.Success(new WebhookDeliveryDto(deliveryId, eventId, "Queued", 0, now, null));
    }
}

public sealed record ReplayWebhookDeliveryCommand(Guid Id, Guid DeliveryId) : ICommand<WebhookDeliveryDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<WebhookDeliveryDto>
{
    string IPermissionGuarded.Permission => "webhook.manage";

    string IAuditedCommand.AuditAction => "webhook.replay";

    AuditDetails IAuditedCommand<WebhookDeliveryDto>.Audit(WebhookDeliveryDto response, OrganizationId? organization) => AuditDetails.On("webhook", Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("webhook", Id);
}

public sealed class ReplayWebhookDeliveryHandler(IWebhookDeliveryStore deliveries, IClock clock) : ICommandHandler<ReplayWebhookDeliveryCommand, WebhookDeliveryDto>
{
    public async Task<Result<WebhookDeliveryDto>> HandleAsync(ReplayWebhookDeliveryCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await deliveries.FindForReplayAsync(command.Id, command.DeliveryId, cancellationToken) is not { } found)
        {
            return Result.Failure<WebhookDeliveryDto>(Error.NotFound("webhook.delivery_not_found", "No such delivery."));
        }

        return found.HasPayload
            ? Result.Success(await deliveries.RequeueAsync(command.DeliveryId, clock.UtcNow, cancellationToken))
            : Result.Failure<WebhookDeliveryDto>(Error.Conflict("webhook.delivery_expired", "The event is no longer kept, so it cannot be sent again."));
    }
}
