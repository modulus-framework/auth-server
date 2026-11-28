using System.Security.Cryptography;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>The Pending user an invitation is for, and the address it was sent to. <c>OwnerRequestId</c> marks the invitation of an organization's first owner (FR-RLM-001).</summary>
public sealed record InvitationTarget(Guid UserId, string Email, string EmailNormalized, string? Locale, Guid? OwnerRequestId = null);

/// <summary>The newest invitation row of a user. <c>EmailStillPresent</c> is false when the invited address is no longer one of the user's addresses, which invalidates the invitation.</summary>
public sealed record InvitationRecord(Guid Id, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, DateTimeOffset? UsedAt, DateTimeOffset? RevokedAt, bool EmailStillPresent);

/// <summary>Persistence of invitations. Each call is one transaction in one organization; only the SHA-256 of a token is stored.</summary>
public interface IInvitationStore
{
    /// <summary>True when the user exists in this organization (row-level security hides every other organization's users).</summary>
    Task<bool> UserExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>A Pending user with an email (primary first), or null.</summary>
    Task<InvitationTarget?> FindPendingUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Ends the user's earlier unused invitations, stores the new one and writes the audit event in one transaction. Returns the token row id.</summary>
    Task<Guid> StoreAsync(Guid organizationId, InvitationTarget target, byte[] tokenHash, DateTimeOffset now, DateTimeOffset expiresAt, string actorType, Guid actorId, string correlationId, CancellationToken cancellationToken);

    /// <summary>
    /// The Pending user of an organization's future owner: the one that already has this address, otherwise a new one (with its <c>user.created</c> event and audit, in one transaction).
    /// Null when the address belongs to a user who is no longer Pending.
    /// </summary>
    Task<InvitationTarget?> EnsureOwnerInviteeAsync(Guid organizationId, EmailAddress email, string correlationId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Revokes the user's open invitations with an audit event. False when there was none.</summary>
    Task<bool> RevokeAsync(Guid organizationId, Guid userId, DateTimeOffset now, string actorType, Guid actorId, string correlationId, CancellationToken cancellationToken);

    /// <summary>The newest invitation of the user, or null when the user was never invited.</summary>
    Task<InvitationRecord?> GetLatestAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The target of an invitation that is unused, not revoked, not expired, for a Pending user; null otherwise. Changes nothing.</summary>
    Task<InvitationTarget?> PeekAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// One transaction: uses the token atomically, stores the password, marks the invited email verified (the link proved it), moves the user Pending to Active, ends other invitations and
    /// audits. An owner invitation also records the acceptance and grants <c>organization-owner</c> in the same transaction. False when the token is no longer valid, the address is already
    /// verified for another user, or the owner invitation is no longer the current one.
    /// </summary>
    Task<bool> RedeemAsync(Guid organizationId, byte[] tokenHash, string passwordHash, string algorithm, DateTimeOffset now, string correlationId, CancellationToken cancellationToken);
}

public sealed record InvitationOptions
{
    /// <summary>The platform default; an organization may choose 1 to 7 days (<see cref="IOrganizationInvitationPolicy"/>). Decided by the owner.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(IOrganizationInvitationPolicy.DefaultDays);

    public string AcceptPath { get; init; } = "auth/accept-invitation";
}

/// <summary>Invitation lifecycle (T-INV): send or resend, revoke, redeem. The invited email is where the link goes and what the redemption verifies.</summary>
public sealed class InvitationService(IInvitationStore store, IPasswordHasher hasher, IOrganizationPasswordPolicy passwords, NewPasswordPolicy newPasswords, INotificationSender notifications, TimeProvider time, ICorrelationContext correlation, InvitationOptions? options = null, IOrganizationInvitationPolicy? policy = null) : IInvitationPort
{
    public static readonly Error InvalidToken = Error.Validation("invitation.invalid_token", "The invitation is invalid or has expired.");
    public static readonly Error NotInvitable = Error.Conflict("invitation.not_invitable", "Only a Pending user with an email address can be invited.");

    public static readonly Error NotFound = Error.NotFound("invitation.not_found", "This user has not been invited.");

    public async Task<Result<InvitationDto>> SendAsync(Guid organizationId, Uri organizationBaseUri, Guid userId, string actorType, Guid actorId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organizationBaseUri);
        if (await store.FindPendingUserAsync(organizationId, userId, cancellationToken) is not { } target)
        {
            return Result.Failure<InvitationDto>(await store.UserExistsAsync(organizationId, userId, cancellationToken) ? NotInvitable : Error.NotFound("user.not_found", "No such user."));
        }

        return Result.Success(await IssueAsync(organizationId, organizationBaseUri, target, actorType, actorId, cancellationToken));
    }

    /// <summary>
    /// FR-RLM-001: invites the future owner of an organization. The invitation grants the role only if its request id is still the current one when it is accepted. Throws when the address cannot be
    /// invited or the mail could not be queued, so that the outbox retries.
    /// </summary>
    public async Task SendOwnerAsync(Guid organizationId, OpenOwnerInvitation invitation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        var email = EmailAddress.Parse(invitation.Email);
        var invitee = email.IsFailure ? null : await store.EnsureOwnerInviteeAsync(organizationId, email.Value, correlation.Id, time.GetUtcNow(), cancellationToken);
        if (invitee is null)
        {
            throw new InvalidOperationException("The owner's address cannot be invited."); // no address in the message
        }

        var sent = await IssueAsync(organizationId, invitation.Issuer, invitee with { OwnerRequestId = invitation.RequestId }, "system", Guid.Empty, cancellationToken);
        if (sent.NotificationQueued != true)
        {
            throw new InvalidOperationException("The owner invitation mail could not be queued.");
        }
    }

    private async Task<InvitationDto> IssueAsync(Guid organizationId, Uri organizationBaseUri, InvitationTarget target, string actorType, Guid actorId, CancellationToken cancellationToken)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = time.GetUtcNow();
        // The expiry is fixed here, when the invitation is issued: a later change of the organization's setting does not touch invitations already sent.
        var lifetime = policy is null ? InvitationOptions.DefaultLifetime : await policy.LifetimeAsync(organizationId, cancellationToken);
        var expires = now + lifetime;
        var id = await store.StoreAsync(organizationId, target, Hash(token), now, expires, actorType, actorId, correlation.Id, cancellationToken);
        var link = new Uri(organizationBaseUri, (options ?? new InvitationOptions()).AcceptPath.TrimStart('/') + "?token=" + token).ToString();

        // The invitation is valid whether or not the mail could be queued; the caller is told which happened and can send again.
        var queued = false;
        try
        {
            queued = await notifications.EnqueueAsync(
                new NotificationRequest(organizationId, TemplateKeys.Enrollment, target.Locale ?? "en", target.Email, "invite:" + id.ToString("N"), new Dictionary<string, string>
                {
                    ["link"] = link,
                    ["expires_in_minutes"] = ((int)lifetime.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture),
                }),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            queued = false;
        }

        return new InvitationDto(InvitationStatuses.Pending, now, expires, null, null, queued);
    }

    public async Task<Result<InvitationDto>> RevokeAsync(Guid organizationId, Guid userId, string actorType, Guid actorId, CancellationToken cancellationToken)
    {
        await store.RevokeAsync(organizationId, userId, time.GetUtcNow(), actorType, actorId, correlation.Id, cancellationToken);
        return await GetAsync(organizationId, userId, cancellationToken);
    }

    public async Task<Result<InvitationDto>> GetAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        await store.GetLatestAsync(organizationId, userId, cancellationToken) is { } record ? Result.Success(ToDto(record, time.GetUtcNow())) : Result.Failure<InvitationDto>(NotFound);

    private static InvitationDto ToDto(InvitationRecord r, DateTimeOffset now)
    {
        // An invitation whose address is no longer the user's is dead: it shows as revoked, because a new one is needed.
        var status = r.UsedAt is not null ? InvitationStatuses.Accepted
            : r.RevokedAt is not null || !r.EmailStillPresent ? InvitationStatuses.Revoked
            : r.ExpiresAt <= now ? InvitationStatuses.Expired
            : InvitationStatuses.Pending;
        return new InvitationDto(status, r.IssuedAt, r.ExpiresAt, r.UsedAt, r.RevokedAt, null);
    }

    public async Task<Result> RedeemAsync(Guid organizationId, string? token, string? newPassword, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128)
        {
            return Result.Failure(InvalidToken);
        }

        var hash = Hash(token);
        var now = time.GetUtcNow();
        if (await store.PeekAsync(organizationId, hash, now, cancellationToken) is not { } target)
        {
            return Result.Failure(InvalidToken);
        }

        // Policy before use, as in the reset: a weak password does not burn the invitation.
        var policy = await newPasswords.CheckAsync(newPassword, target.EmailNormalized, await passwords.MinimumLengthAsync(organizationId, cancellationToken), cancellationToken);
        if (policy.IsFailure)
        {
            return policy;
        }

        return await store.RedeemAsync(organizationId, hash, await hasher.HashAsync(newPassword!, cancellationToken), hasher.Algorithm, now, correlation.Id, cancellationToken) ? Result.Success() : Result.Failure(InvalidToken);
    }

    private static byte[] Hash(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
}

/// <summary>Invites (or re-invites) a Pending user. A new invitation ends the earlier one. Audited by the invitation store in the transaction that changes the tokens (<c>user.invitation.send</c>).</summary>
public sealed record SendInvitationCommand(Guid UserId, string? IdempotencyKey) : ICommand<InvitationDto>, IOrganizationScopedCommand, IPermissionGuarded, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "user.invite";
}

/// <summary>Ends the open invitation of a user. Idempotent.</summary>
public sealed record RevokeInvitationCommand(Guid UserId) : ICommand<InvitationDto>, IOrganizationScopedCommand, IPermissionGuarded
{
    string IPermissionGuarded.Permission => "user.invite";
}

/// <summary>The organization and the actor come from the request context, the link host from the organization's own issuer, never from a request header or body.</summary>
public sealed class InvitationHandlers(IInvitationPort port, IOrganizationContextAccessor context, ICurrentActor actor) :
    ICommandHandler<SendInvitationCommand, InvitationDto>,
    ICommandHandler<RevokeInvitationCommand, InvitationDto>
{
    public Task<Result<InvitationDto>> HandleAsync(SendInvitationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = context.Current ?? throw new OrganizationContextMissingException();
        return port.SendAsync(organization.OrganizationId.Value, organization.Issuer, command.UserId, actor.Actor.Type, actor.Actor.Id ?? Guid.Empty, cancellationToken);
    }

    public Task<Result<InvitationDto>> HandleAsync(RevokeInvitationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = context.Current ?? throw new OrganizationContextMissingException();
        return port.RevokeAsync(organization.OrganizationId.Value, command.UserId, actor.Actor.Type, actor.Actor.Id ?? Guid.Empty, cancellationToken);
    }
}

public sealed class InvitationQueries(IInvitationPort port, IPermissionAuthorizer authorizer, IOrganizationContextAccessor context)
{
    public async Task<Result<InvitationDto>> GetAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("user.read", cancellationToken))
        {
            return Result.Failure<InvitationDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        var organization = context.Current ?? throw new OrganizationContextMissingException();
        return await port.GetAsync(organization.OrganizationId.Value, userId, cancellationToken);
    }
}
