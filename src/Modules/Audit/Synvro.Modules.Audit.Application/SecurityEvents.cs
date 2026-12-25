using System.Globalization;
using System.Text;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Application;

/// <summary>A place in the newest-first order. The id tells events of the same instant apart.</summary>
public sealed record SecurityEventPosition(DateTimeOffset OccurredAt, Guid Id);

/// <summary>Reads the security events inside the current unit of work, with the caller's rights.</summary>
public interface ISecurityEventReader
{
    /// <summary>Events of <paramref name="organization"/>, newest first, starting after <paramref name="after"/>.</summary>
    Task<IReadOnlyList<SecurityEventDto>> ListAsync(Guid organization, string? severity, SecurityEventPosition? after, int limit, CancellationToken cancellationToken);
}

/// <summary>The security events of the request's organization (FR-AUD-005, permission <c>audit.read</c>).</summary>
public sealed class SecurityEventQueries(ISecurityEventReader reader, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context)
{
    public async Task<Result<SecurityEventPage>> ListAsync(string? severity, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("audit.read", cancellationToken))
        {
            return Result.Failure<SecurityEventPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (severity is not (null or "info" or "low" or "medium" or "high" or "critical"))
        {
            return Result.Failure<SecurityEventPage>(Error.Validation("audit.filter_invalid", "'severity' is 'info', 'low', 'medium', 'high' or 'critical'."));
        }

        SecurityEventPosition? after = null;
        if (cursor is not null && (after = Decode(cursor)) is null)
        {
            return Result.Failure<SecurityEventPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
        }

        var size = Math.Clamp(limit ?? AuditEventQueries.DefaultPageSize, 1, AuditEventQueries.MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await reader.ListAsync(organization, severity, after, size + 1, cancellationToken);
            var page = rows.Take(size).ToList();
            var next = rows.Count > size ? Encode(new SecurityEventPosition(page[^1].OccurredAt, page[^1].Id)) : null;
            return Result.Success(new SecurityEventPage(page, next));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static string Encode(SecurityEventPosition position) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{position.OccurredAt.UtcTicks}.{position.Id:N}"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static SecurityEventPosition? Decode(string cursor)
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
            && Guid.TryParseExact(parts[1], "N", out var id)
                ? new SecurityEventPosition(new DateTimeOffset(ticks, TimeSpan.Zero), id)
                : null;
    }
}
