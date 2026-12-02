using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Application;

/// <summary>
/// The person's own <c>user.sign_in</c> records: a successful one has the person as its actor, a refused one the person as its target. Both are read inside one read-only unit of work and merged
/// newest first. Nothing but time, outcome, methods and the fixed failure code is passed on.
/// </summary>
public sealed class OwnSignInHistory(IAuditEventReader reader, IUnitOfWork unitOfWork, IOrganizationContextAccessor context) : IOwnSignInHistory
{
    private const string Action = "user.sign_in";

    public async Task<IReadOnlyList<OwnSignIn>> ListAsync(Guid userId, int limit, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        limit = Math.Clamp(limit, 1, 100);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var succeeded = await reader.SearchAsync(organization, new AuditEventFilter(null, null, userId, null, Action, "success", null), null, limit, cancellationToken);
            var refused = await reader.SearchAsync(organization, new AuditEventFilter(null, null, null, userId.ToString(), Action, "failure", null), null, limit, cancellationToken);
            return [.. succeeded.Concat(refused).Select(r => r.Event).OrderByDescending(e => e.OccurredAt).Take(limit).Select(Of)];
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static OwnSignIn Of(AuditEventDto e)
    {
        var methods = e.Data.ValueKind == System.Text.Json.JsonValueKind.Object && e.Data.TryGetProperty("methods", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Array
            ? m.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList()
            : [];
        var failure = e.Data.ValueKind == System.Text.Json.JsonValueKind.Object && e.Data.TryGetProperty("failure", out var f) ? f.GetString() : null;
        return new OwnSignIn(e.OccurredAt, e.Outcome, methods, failure);
    }
}
