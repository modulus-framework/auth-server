namespace Synvro.BuildingBlocks.Application.Events;

/// <summary>
/// Queues an integration event in the transactional outbox, inside the current unit of work: the event exists if and only if the change commits (Constitution V).
/// The dispatcher publishes it afterwards (at least once, so consumers are idempotent).
/// </summary>
public interface IEventOutbox
{
    Task EnqueueAsync(EventEnvelope envelope, CancellationToken cancellationToken);
}
