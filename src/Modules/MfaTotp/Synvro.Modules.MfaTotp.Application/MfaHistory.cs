using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Contracts;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.MfaTotp.Application;

/// <summary>
/// The MFA history of one user (FR-MFA-007, AS-MFA-10; permission <c>mfa.history.read</c>), made of the audit records whose action starts with <c>user.mfa.</c> and whose target is that user. The user
/// must belong to the request's organization: an unknown one is 404, not an empty list. A record of any other action is not shown, and neither is anything but the event, the method and the actor.
/// </summary>
public sealed class MfaHistoryQueries(IUserAuditTrail trail, IUserDirectory users, IPermissionAuthorizer authorizer, IOrganizationContextAccessor context)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
    private const string Prefix = "user.mfa.";

    public async Task<Result<MfaHistoryPage>> ListAsync(Guid userId, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("mfa.history.read", cancellationToken))
        {
            return Result.Failure<MfaHistoryPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (!await users.ExistsAsync(organization, userId, cancellationToken))
        {
            return Result.Failure<MfaHistoryPage>(Error.NotFound("user.not_found", "No such user."));
        }

        var page = await trail.ListAsync(userId, Prefix, Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize), cursor, cancellationToken);
        return page is null
            ? Result.Failure<MfaHistoryPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."))
            : Result.Success(new MfaHistoryPage([.. page.Items.Select(Of).OfType<MfaHistoryItem>()], page.NextCursor));
    }

    /// <summary>An action this history shows, or null for one it does not.</summary>
    private static MfaHistoryItem? Of(AuditEventDto e) => e.Action switch
    {
        "user.mfa.enroll" => new MfaHistoryItem(e.OccurredAt, "enrolled", "totp", e.ActorId),
        "user.mfa.remove" => new MfaHistoryItem(e.OccurredAt, "removed", "totp", e.ActorId),
        "user.mfa.reset" => new MfaHistoryItem(e.OccurredAt, "reset", "totp", e.ActorId),
        "user.mfa.verify" => new MfaHistoryItem(e.OccurredAt, "challenge_failed", "totp", e.ActorId),
        "user.mfa.recovery_codes.regenerate" => new MfaHistoryItem(e.OccurredAt, "recovery_codes_regenerated", "recovery_code", e.ActorId),
        "user.mfa.recovery_code.use" => new MfaHistoryItem(e.OccurredAt, "recovery_code_used", "recovery_code", e.ActorId),
        _ => null,
    };
}
