using System.Text.Json;

namespace Synvro.BuildingBlocks.Application.Events;

/// <summary>An outbox event as a consumer sees it. <c>Data</c> is the event payload (ids and non-sensitive fields only, Constitution IV).</summary>
public sealed record EventMessage(Guid Id, Guid? OrganizationId, string Type, EventActor Actor, JsonElement Data, string CorrelationId, DateTimeOffset OccurredAt);

/// <summary>
/// A module's subscription to one integration event type. The dispatcher calls it at least once, so it must be idempotent; it is recorded per <see cref="Consumer"/> and event id
/// (<c>core.consumed_events</c>) so a redelivery after success is skipped. Throwing means "try again later": the message is retried with a growing delay and dead-lettered after a limit.
/// A handler gets its own scope, and sets the organization context itself when it needs one.
/// </summary>
public interface IIntegrationEventConsumer
{
    /// <summary>Stable name of the consumer, for example <c>keys.provisioning</c>. Part of the idempotency key: never rename it.</summary>
    string Consumer { get; }

    string EventType { get; }

    Task HandleAsync(EventMessage message, CancellationToken cancellationToken);
}
