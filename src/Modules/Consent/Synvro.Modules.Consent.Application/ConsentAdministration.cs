using System.Globalization;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Consent.Contracts;

namespace Synvro.Modules.Consent.Application;

public sealed record AdminConsent(Guid Id, Guid UserId, Guid ApplicationId, IReadOnlyList<string> Scopes, DateTimeOffset GrantedAt, DateTimeOffset? ExpiresAt);

/// <summary>Where a page ended: the list is newest first.</summary>
public sealed record ConsentPosition(DateTimeOffset GrantedAt, Guid Id);

public sealed record RevokedConsent(Guid UserId, Guid ApplicationId);

public sealed record ConsentCount(Guid Id, long Count);

/// <summary>Consents of a whole organization, inside the current unit of work.</summary>
public interface IConsentAdminStore
{
    Task<IReadOnlyList<AdminConsent>> ListLiveAsync(Guid organization, Guid? user, Guid? application, ConsentPosition? after, int limit, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Ends one consent and queues its event. Answers also for one already ended with nothing newer in its place, so that ending the tokens can be tried again; null for anything else.
    /// </summary>
    Task<RevokedConsent?> RevokeAsync(Guid organization, Guid consent, Guid by, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Live consents counted by application, or by person; the largest first.</summary>
    Task<IReadOnlyList<ConsentCount>> CountAsync(Guid organization, bool byUser, int limit, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The list of an organization's consents (permission <c>consent.read</c>).</summary>
public sealed class ConsentAdminQueries(IConsentAdminStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context, IClock clock)
{
    public const int MaxLimit = 100;

    public async Task<Result<(IReadOnlyList<AdminConsent> Items, string? NextCursor)>> ListAsync(Guid? user, Guid? application, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("consent.read", cancellationToken))
        {
            return Result.Failure<(IReadOnlyList<AdminConsent>, string?)>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        var take = limit ?? 50;
        ConsentPosition? after = null;
        if (take is < 1 or > MaxLimit || (cursor is not null && (after = Parse(cursor)) is null))
        {
            return Result.Failure<(IReadOnlyList<AdminConsent>, string?)>(Error.Validation("consent.query_invalid", $"'limit' is 1 to {MaxLimit} and 'cursor' is one this list gave."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var found = await store.ListLiveAsync(organization, user, application, after, take + 1, clock.UtcNow, cancellationToken);
            var page = found.Take(take).ToList();
            var next = found.Count > take ? FormattableString.Invariant($"{page[^1].GrantedAt.UtcTicks}.{page[^1].Id:N}") : null;
            return Result.Success<(IReadOnlyList<AdminConsent>, string?)>((page, next));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static ConsentPosition? Parse(string cursor) =>
        cursor.Split('.') is [var ticks, var id] && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at <= DateTimeOffset.MaxValue.Ticks
        && Guid.TryParseExact(id, "N", out var last)
            ? new ConsentPosition(new DateTimeOffset(at, TimeSpan.Zero), last)
            : null;
}

/// <summary>FR-CNS-003, AS-CNS-04: an administrator ends one consent. The caller of the command then ends the application's tokens for that person.</summary>
public sealed record RevokeConsentCommand(Guid ConsentId) : ICommand<RevokedConsent>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<RevokedConsent>
{
    string IPermissionGuarded.Permission => "consent.revoke";

    string IAuditedCommand.AuditAction => "consent.revoke";

    AuditDetails IAuditedCommand<RevokedConsent>.Audit(RevokedConsent response, OrganizationId? organization) => AuditDetails.On("user", response.UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class RevokeConsentHandler(IConsentAdminStore store, IOrganizationContextAccessor context, ICurrentActor actor, IClock clock) : ICommandHandler<RevokeConsentCommand, RevokedConsent>
{
    public async Task<Result<RevokedConsent>> HandleAsync(RevokeConsentCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        return await store.RevokeAsync(organization, command.ConsentId, actor.Actor.Id ?? Guid.Empty, clock.UtcNow, cancellationToken) is { } revoked
            ? Result.Success(revoked)
            : Result.Failure<RevokedConsent>(Error.NotFound("consent.not_found", "No such consent."));
    }
}

/// <summary>FR-CNS-004, AS-CNS-05: the report, by application or by person. A command because taking it is audited.</summary>
public sealed record ConsentReportCommand(string? GroupBy) : ICommand<ConsentReport>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ConsentReport>
{
    string IPermissionGuarded.Permission => "consent.read";

    string IAuditedCommand.AuditAction => "consent.report";

    AuditDetails IAuditedCommand<ConsentReport>.Audit(ConsentReport response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed record ConsentReport(bool ByUser, IReadOnlyList<ConsentCount> Counts, bool Truncated, DateTimeOffset GeneratedAt);

public sealed class ConsentReportHandler(IConsentAdminStore store, IOrganizationContextAccessor context, IClock clock) : ICommandHandler<ConsentReportCommand, ConsentReport>
{
    public const int MaxLines = 1000;

    public async Task<Result<ConsentReport>> HandleAsync(ConsentReportCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (command.GroupBy is not (null or "application" or "user"))
        {
            return Result.Failure<ConsentReport>(Error.Validation("consent.query_invalid", "'groupBy' is 'application' or 'user'."));
        }

        var byUser = command.GroupBy == "user";
        var now = clock.UtcNow;
        var counts = await store.CountAsync(organization, byUser, MaxLines + 1, now, cancellationToken);
        return Result.Success(new ConsentReport(byUser, [.. counts.Take(MaxLines)], counts.Count > MaxLines, now));
    }
}
