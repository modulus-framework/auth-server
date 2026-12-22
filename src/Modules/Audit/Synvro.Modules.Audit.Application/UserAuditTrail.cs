using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Application;

/// <summary>The records of <see cref="IUserAuditTrail"/>, read inside one read-only unit of work with the request organization's own rights. A page has at most 200 records.</summary>
public sealed class UserAuditTrail(IAuditEventReader reader, IUnitOfWork unitOfWork, IOrganizationContextAccessor context) : IUserAuditTrail
{
    public async Task<AuditEventPage?> ListAsync(Guid userId, string actionPrefix, int limit, string? cursor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(actionPrefix);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        AuditPosition? after = null;
        if (cursor is not null && (after = AuditEventQueries.Decode(cursor)) is null)
        {
            return null;
        }

        var size = Math.Clamp(limit, 1, AuditEventQueries.MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await reader.SearchAsync(organization, new AuditEventFilter(null, null, null, userId.ToString(), null, null, null, actionPrefix), after, size + 1, cancellationToken);
            var page = rows.Take(size).ToList();
            var next = rows.Count > size ? AuditEventQueries.Encode(new AuditPosition(page[^1].Event.OccurredAt, page[^1].Seq)) : null;
            return new AuditEventPage([.. page.Select(r => r.Event)], next);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
