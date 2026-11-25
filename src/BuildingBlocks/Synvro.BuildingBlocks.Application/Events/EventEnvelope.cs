using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.BuildingBlocks.Application.Events;

/// <summary>Who caused an event (a user, platform admin, application or the system).</summary>
public sealed record EventActor(string Type, Guid? Id);

/// <summary>
/// Envelope of every integration event: <c>{ id, type, occurredAt, organizationId, correlationId, actor, data }</c>.
/// <c>Data</c> carries ids and non-sensitive fields only; it never holds secrets or personal data beyond ids (Constitution IV).
/// </summary>
public sealed record EventEnvelope(
    Guid Id,
    string Type,
    DateTimeOffset OccurredAt,
    OrganizationId? OrganizationId,
    string CorrelationId,
    EventActor Actor,
    object Data)
{
    public static EventEnvelope Create(string type, OrganizationId? organizationId, string correlationId, EventActor actor, object data, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(clock);

        return new EventEnvelope(Guid.CreateVersion7(), type, clock.UtcNow, organizationId, correlationId, actor, data);
    }
}
