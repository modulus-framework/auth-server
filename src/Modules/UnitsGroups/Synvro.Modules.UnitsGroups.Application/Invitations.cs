using System.Security.Cryptography;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.UnitsGroups.Contracts;
using Synvro.Modules.UnitsGroups.Domain;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UnitsGroups.Application;

/// <summary>A new invitation as the admin API shows it: never the token or the address.</summary>
public sealed record UnitInvitationDto(Guid Id, DateTimeOffset ExpiresAt, bool NotificationQueued);

/// <summary>An invitation that can still be used.</summary>
public sealed record OpenUnitInvitation(Guid Id, Guid UnitId, byte[] EmailHash, string Role);

/// <summary>Persistence of unit invitations, inside the unit of work of the organization.</summary>
public interface IUnitInvitationStore
{
    Task<int> CountOpenAsync(Guid unitId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>When the newest open invitation of the address to the unit was made, or null.</summary>
    Task<DateTimeOffset?> LatestOpenAsync(Guid unitId, byte[] emailHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Ends the open invitations of the address to the unit, forgets those long expired, and stores the new one.</summary>
    Task AddAsync(Guid organizationId, Guid id, Guid unitId, byte[] emailHash, string role, byte[] tokenHash, Guid invitedBy, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task RevokeAsync(Guid unitId, Guid invitationId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The invitation of the token when it is unused, not revoked and not expired. <paramref name="forUpdate"/> locks it until the unit of work ends.</summary>
    Task<OpenUnitInvitation?> FindOpenAsync(byte[] tokenHash, DateTimeOffset now, bool forUpdate, CancellationToken cancellationToken);

    Task MarkAcceptedAsync(Guid id, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>How addresses and tokens of unit invitations are compared.</summary>
public static class UnitInvitationRules
{
    public const int MaxOpenPerUnit = 200;

    public const string AcceptPath = "auth/accept-unit-invitation";

    public static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(5);

    public static bool IsAddress(string? email) =>
        email is { Length: > 2 and <= 254 } && email.Count(c => c == '@') == 1 && email[0] != '@' && email[^1] != '@' && !email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or ',' or ';');

    public static byte[] HashAddress(string email) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()));

    public static byte[] HashToken(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));

    public static bool IsToken(string? token) => token is { Length: > 0 and <= 128 };
}

/// <summary>
/// FR-ORG-002, AS-ORG-03: invite an address to a unit. The link works once, expires (the organization's invitation lifetime) and only for a signed-in account whose verified address is
/// the invited one. The answer says nothing about whether such an account exists.
/// </summary>
public sealed record InviteToUnitCommand(Guid UnitId, string? Email, string? Role, string? IdempotencyKey = null)
    : ICommand<UnitInvitationDto>, IOrganizationScopedCommand, IResourceScoped, IAuditedCommand<UnitInvitationDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "unit.member.manage";

    ResourceScope IResourceScoped.Scope => ResourceScope.Unit(UnitId);

    string IAuditedCommand.AuditAction => "unit.invitation.send";

    AuditDetails IAuditedCommand<UnitInvitationDto>.Audit(UnitInvitationDto response, OrganizationId? organization) => AuditDetails.On("unit", UnitId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class InviteToUnitHandler(
    IUnitStore units,
    IUnitInvitationStore invitations,
    IOrganizationContextAccessor context,
    ICurrentActor actor,
    IRoleGrantGate gate,
    INotificationSender notifications,
    TimeProvider time,
    IOrganizationInvitationPolicy? policy = null) : ICommandHandler<InviteToUnitCommand, UnitInvitationDto>
{
    public async Task<Result<UnitInvitationDto>> HandleAsync(InviteToUnitCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var current = context.Current ?? throw new OrganizationContextMissingException();
        var organization = current.OrganizationId.Value;
        if (await units.FindAsync(command.UnitId, forUpdate: true, cancellationToken) is not { } unit)
        {
            return Result.Failure<UnitInvitationDto>(UnitErrors.NotFound);
        }

        var role = command.Role ?? UnitRoles.Member;
        if (!UnitRoles.IsValid(role))
        {
            return Result.Failure<UnitInvitationDto>(Error.Validation("unit.member_role_invalid", "The role must be 'member' or 'unit-admin'."));
        }

        var email = command.Email?.Trim();
        if (!UnitInvitationRules.IsAddress(email) || actor.Actor.Id is not { } by)
        {
            return Result.Failure<UnitInvitationDto>(Error.Validation("unit.invitation_email_invalid", "An email address is required."));
        }

        if (unit.Unit.Status == UnitStatus.Disabled)
        {
            return Result.Failure<UnitInvitationDto>(Error.Conflict("unit.disabled", "Nobody is invited to a disabled unit."));
        }

        if (role == UnitRoles.UnitAdmin)
        {
            var allowed = await gate.CheckUnitAdminAsync(command.UnitId, cancellationToken);
            if (allowed.IsFailure)
            {
                return Result.Failure<UnitInvitationDto>(allowed.Error);
            }
        }

        var now = time.GetUtcNow();
        var hash = UnitInvitationRules.HashAddress(email!);
        if (await invitations.LatestOpenAsync(command.UnitId, hash, now, cancellationToken) is { } latest && now - latest < UnitInvitationRules.ResendAfter)
        {
            return Result.Failure<UnitInvitationDto>(Error.Conflict("unit.invitation_recent", "This address was invited a moment ago; wait before sending again."));
        }

        if (await invitations.CountOpenAsync(command.UnitId, now, cancellationToken) >= UnitInvitationRules.MaxOpenPerUnit)
        {
            return Result.Failure<UnitInvitationDto>(Error.Conflict("unit.too_many_invitations", "This unit has too many open invitations; revoke some or let them expire."));
        }

        var lifetime = policy is null ? TimeSpan.FromDays(IOrganizationInvitationPolicy.DefaultDays) : await policy.LifetimeAsync(organization, cancellationToken);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = Guid.CreateVersion7();
        await invitations.AddAsync(organization, id, command.UnitId, hash, role, UnitInvitationRules.HashToken(token), by, now, now + lifetime, cancellationToken);
        // Queued before the commit: should the invitation not be stored after all, the mail holds a link that does nothing. Nothing an administrator wrote goes into it.
        var queued = await notifications.EnqueueAsync(
            new NotificationRequest(organization, TemplateKeys.UnitInvitation, "en", email!, "unit-invite:" + id.ToString("N"), new Dictionary<string, string>
            {
                ["link"] = new Uri(current.Issuer, UnitInvitationRules.AcceptPath).ToString() + "?token=" + token,
                ["expires_in_minutes"] = ((int)lifetime.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture),
            }),
            cancellationToken);
        return Result.Success(new UnitInvitationDto(id, now + lifetime, queued));
    }
}

/// <summary>FR-ORG-002: end an invitation that was not used. Succeeds when there is none, so a repeated request finishes the job.</summary>
public sealed record RevokeUnitInvitationCommand(Guid UnitId, Guid InvitationId)
    : ICommand<UnitMemberDto>, IOrganizationScopedCommand, IResourceScoped, IAuditedCommand<UnitMemberDto>
{
    string IPermissionGuarded.Permission => "unit.member.manage";

    ResourceScope IResourceScoped.Scope => ResourceScope.Unit(UnitId);

    string IAuditedCommand.AuditAction => "unit.invitation.revoke";

    AuditDetails IAuditedCommand<UnitMemberDto>.Audit(UnitMemberDto response, OrganizationId? organization) => AuditDetails.On("unit", UnitId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class RevokeUnitInvitationHandler(IUnitStore units, IUnitInvitationStore invitations, TimeProvider time) : ICommandHandler<RevokeUnitInvitationCommand, UnitMemberDto>
{
    public async Task<Result<UnitMemberDto>> HandleAsync(RevokeUnitInvitationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await units.FindAsync(command.UnitId, forUpdate: false, cancellationToken) is null)
        {
            return Result.Failure<UnitMemberDto>(UnitErrors.NotFound);
        }

        await invitations.RevokeAsync(command.UnitId, command.InvitationId, time.GetUtcNow(), cancellationToken);
        return Result.Success(new UnitMemberDto(Guid.Empty, string.Empty));
    }
}

/// <summary>The invited person accepts (no permission: the link and their verified address are the authority). Audited here, with them as the actor.</summary>
public sealed record AcceptUnitInvitationCommand(Guid UserId, string Token) : ICommand<UnitMemberDto>, IOrganizationScopedCommand;

public sealed class AcceptUnitInvitationHandler(
    IUnitStore units,
    IUnitInvitationStore invitations,
    IUserProfileReader profiles,
    IOrganizationContextAccessor context,
    IAuditWriter audit,
    ICorrelationContext correlation,
    TimeProvider time) : ICommandHandler<AcceptUnitInvitationCommand, UnitMemberDto>
{
    internal static Error Invalid => Error.Validation("unit.invitation_invalid", "The invitation is invalid or has expired.");

    public async Task<Result<UnitMemberDto>> HandleAsync(AcceptUnitInvitationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId;
        var now = time.GetUtcNow();
        // The tree lock first, as everywhere the unit is changed, then the invitation: a delete of the unit and two uses of one link each wait their turn.
        await units.LockTreeAsync(cancellationToken);
        if (!UnitInvitationRules.IsToken(command.Token)
            || await invitations.FindOpenAsync(UnitInvitationRules.HashToken(command.Token), now, forUpdate: true, cancellationToken) is not { } invitation
            || await profiles.FindAsync(organization.Value, command.UserId, cancellationToken) is not { EmailVerified: true, Email: { } email }
            || !CryptographicOperations.FixedTimeEquals(UnitInvitationRules.HashAddress(email), invitation.EmailHash)
            || await units.FindAsync(invitation.UnitId, forUpdate: true, cancellationToken) is not { } unit
            || unit.Unit.Status == UnitStatus.Disabled)
        {
            return Result.Failure<UnitMemberDto>(Invalid);
        }

        // An invitation as a member does not take the administration away from someone who has it.
        var role = invitation.Role == UnitRoles.Member && await units.IsAdminAsync(invitation.UnitId, command.UserId, cancellationToken) ? UnitRoles.UnitAdmin : invitation.Role;
        await units.UpsertMemberAsync(organization.Value, invitation.UnitId, command.UserId, role, cancellationToken);
        await invitations.MarkAcceptedAsync(invitation.Id, command.UserId, now, cancellationToken);
        await audit.WriteAsync(new AuditRecord("unit.invitation.accept", organization, new EventActor("user", command.UserId), correlation.Id, now, new AuditTarget("unit", invitation.UnitId.ToString())), cancellationToken);
        return Result.Success(new UnitMemberDto(command.UserId, role));
    }
}

public sealed class UnitInvitationPort(IUnitStore units, IUnitInvitationStore invitations, IUserProfileReader profiles, IOrganizationContextAccessor context, ICommandBus bus, IUnitOfWork unitOfWork, TimeProvider time) : IUnitInvitationPort
{
    public async Task<string?> PeekAsync(Guid userId, string token, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!UnitInvitationRules.IsToken(token) || await profiles.FindAsync(organization, userId, cancellationToken) is not { EmailVerified: true, Email: { } email })
        {
            return null;
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await invitations.FindOpenAsync(UnitInvitationRules.HashToken(token), time.GetUtcNow(), forUpdate: false, cancellationToken) is { } invitation
                && CryptographicOperations.FixedTimeEquals(UnitInvitationRules.HashAddress(email), invitation.EmailHash)
                && await units.FindAsync(invitation.UnitId, forUpdate: false, cancellationToken) is { } unit
                && unit.Unit.Status != UnitStatus.Disabled
                    ? unit.Unit.Name
                    : null;
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<bool> AcceptAsync(Guid userId, string token, CancellationToken cancellationToken) =>
        (await bus.SendAsync(new AcceptUnitInvitationCommand(userId, token), cancellationToken)).IsSuccess;
}
