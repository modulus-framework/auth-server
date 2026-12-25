using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Consent.Contracts;

namespace Synvro.Modules.Consent.Infrastructure;

/// <summary>Queues <c>consent.granted</c> and <c>consent.revoked</c> in the transaction that changes the consent.</summary>
internal static class ConsentEvents
{
    public static Task AddAsync(
        IDbSession session, string type, Guid organization, Guid actor, Guid user, Guid application, string? correlationId, DateTimeOffset at, CancellationToken cancellationToken) =>
        new PostgresEventOutbox(session).EnqueueAsync(
            new EventEnvelope(Guid.CreateVersion7(), type, at, new OrganizationId(organization), correlationId ?? Guid.CreateVersion7().ToString(), new EventActor("user", actor),
                new ConsentChanged(user, application)),
            cancellationToken);
}
