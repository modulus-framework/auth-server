namespace Synvro.BuildingBlocks.Application.Events;

/// <summary>
/// Publishes an organization's integration event in its own transaction, for code that runs outside a command (an event consumer, a job). Inside a command use <see cref="IEventOutbox"/>,
/// which joins the command's unit of work. The envelope must carry the organization id; the write is bound to that organization by row-level security.
/// </summary>
public interface IOrganizationEventPublisher
{
    Task PublishAsync(EventEnvelope envelope, CancellationToken cancellationToken);
}

/// <summary>
/// Set up by the host for each message the dispatcher delivers: the host puts the scope into the state its consumers expect (for example the system actor), because a consumer has no
/// request to take it from.
/// </summary>
public interface IEventScopeInitializer
{
    void Initialize(IServiceProvider scopedServices, EventMessage message);
}
