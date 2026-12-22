using System.Globalization;
using System.Text;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Application;

/// <summary>
/// What to find (FR-AUD-003). Every filter given must match, whole values only; the times include both ends. <paramref name="Actor"/> is who did it and <paramref name="Target"/> what it was done
/// to (owner decision 2026-11-28, spec 015 section 9).
/// </summary>
public sealed record AuditEventFilter(DateTimeOffset? From, DateTimeOffset? To, Guid? Actor, string? Target, string? Action, string? Outcome, string? CorrelationId, string? ActionPrefix = null);

/// <summary>A place in the newest-first order. The sequence number tells records of the same instant apart.</summary>
public sealed record AuditPosition(DateTimeOffset OccurredAt, long Seq);

public sealed record AuditEventRow(AuditEventDto Event, long Seq);

/// <summary>Reads the stored trail inside the current unit of work, with the caller's rights.</summary>
public interface IAuditEventReader
{
    /// <summary>Records of <paramref name="organization"/> that match, newest first, starting after <paramref name="after"/>.</summary>
    Task<IReadOnlyList<AuditEventRow>> SearchAsync(Guid organization, AuditEventFilter filter, AuditPosition? after, int limit, CancellationToken cancellationToken);
}

/// <summary>The query parameters as the caller sent them; <c>from</c> and <c>to</c> are already times.</summary>
public sealed record AuditSearchRequest(DateTimeOffset? From, DateTimeOffset? To, string? Actor, string? Target, string? Action, string? Outcome, string? CorrelationId, int? Limit, string? Cursor);

/// <summary>
/// Search of the audit trail of the request's organization (permission <c>audit.read</c>). A filter that cannot be applied is refused: leaving it out would answer another question than the one
/// asked. The platform's own records, which have no organization, are not reachable here.
/// </summary>
public sealed class AuditEventQueries(IAuditEventReader reader, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
    private const int MaxFilterLength = 200;

    public async Task<Result<AuditEventPage>> SearchAsync(AuditSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("audit.read", cancellationToken))
        {
            return Result.Failure<AuditEventPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (request.From > request.To)
        {
            return Invalid("audit.range_invalid", "'from' must not be after 'to'.");
        }

        Guid? actor = null;
        if (request.Actor is not null)
        {
            if (!Guid.TryParse(request.Actor, out var id))
            {
                return Invalid("audit.filter_invalid", "'actor' is an id.");
            }

            actor = id;
        }

        if (request.Outcome is not (null or "success" or "failure" or "denied"))
        {
            return Invalid("audit.filter_invalid", "'outcome' is 'success', 'failure' or 'denied'.");
        }

        if (new[] { request.Target, request.Action, request.CorrelationId }.Any(v => v is not null && (v.Length is 0 or > MaxFilterLength || v.Any(char.IsControl))))
        {
            return Invalid("audit.filter_invalid", $"'target', 'action' and 'correlationId' have 1 to {MaxFilterLength} characters and no control characters.");
        }

        AuditPosition? after = null;
        if (request.Cursor is not null)
        {
            after = Decode(request.Cursor);
            if (after is null)
            {
                return Invalid("request.invalid_cursor", "The cursor is not valid.");
            }
        }

        var size = Math.Clamp(request.Limit ?? DefaultPageSize, 1, MaxPageSize);
        var filter = new AuditEventFilter(request.From, request.To, actor, request.Target, request.Action, request.Outcome, request.CorrelationId);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await reader.SearchAsync(organization, filter, after, size + 1, cancellationToken);
            var page = rows.Take(size).ToList();
            var next = rows.Count > size ? Encode(new AuditPosition(page[^1].Event.OccurredAt, page[^1].Seq)) : null;
            return Result.Success(new AuditEventPage([.. page.Select(r => r.Event)], next));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static Result<AuditEventPage> Invalid(string code, string message) => Result.Failure<AuditEventPage>(Error.Validation(code, message));

    internal static string Encode(AuditPosition position) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{position.OccurredAt.UtcTicks}.{position.Seq}"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static AuditPosition? Decode(string cursor)
    {
        var padded = cursor.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        var bytes = new byte[padded.Length];
        if (!Convert.TryFromBase64String(padded, bytes, out var length))
        {
            return null;
        }

        var parts = Encoding.ASCII.GetString(bytes, 0, length).Split('.');
        return parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks <= DateTimeOffset.MaxValue.UtcTicks
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
                ? new AuditPosition(new DateTimeOffset(ticks, TimeSpan.Zero), seq)
                : null;
    }
}
