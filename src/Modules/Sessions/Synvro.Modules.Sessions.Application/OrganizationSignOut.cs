using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Application;

public sealed record OrganizationSignedOut(int Sessions, int TokenFamilies);

/// <summary>
/// Lets the running command write the second audit record, into another organization's trail: only the platform database role may (row-level security). Entering is itself audited.
/// </summary>
public interface IPlatformTrailAccess
{
    Task EnterAsync(CancellationToken cancellationToken);
}

/// <summary>
/// FR-SES-013, AS-SES-24: every person of the organization is signed out at once, for an incident. Step-up and a reason (kept out of the audit trail: it holds ids only). One audit
/// record, not one for each session. Machine clients are not touched; people can sign in again.
/// </summary>
public sealed record SignOutOrganizationCommand(string? Reason)
    : ICommand<OrganizationSignedOut>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<OrganizationSignedOut>, IRequiresStepUp
{
    public const int MaxReasonLength = 500;

    string IPermissionGuarded.Permission => "session.revoke_all";

    string IAuditedCommand.AuditAction => "session.revoke_organization";

    AuditDetails IAuditedCommand<OrganizationSignedOut>.Audit(OrganizationSignedOut response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

/// <summary>
/// The sign-out time is set first and is what makes it immediate: sessions, codes and refresh tokens of earlier sign-ins are refused from then on, and the admin API refuses the
/// admin tokens of earlier sign-ins. The rest only tidies: sessions are ended and the back-channel logouts queued here; the token families are revoked by the Worker's sweep (AS-SES-28). After a failure the request is repeated.
/// </summary>
public sealed class SignOutOrganizationHandler(IOrganizationContextAccessor context, IOrganizationSessionSignOut sessions, IOrganizationTokenRevoker tokens)
    : ICommandHandler<SignOutOrganizationCommand, OrganizationSignedOut>
{
    public async Task<Result<OrganizationSignedOut>> HandleAsync(SignOutOrganizationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.Reason) || command.Reason.Trim().Length > SignOutOrganizationCommand.MaxReasonLength)
        {
            return Result.Failure<OrganizationSignedOut>(Error.Validation("session.reason_required", $"A reason of 1 to {SignOutOrganizationCommand.MaxReasonLength} characters is required."));
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var ended = await sessions.SignOutAllAsync(organization, cancellationToken);
        var families = await tokens.QueueSignOutAsync(organization, cancellationToken);
        return Result.Success(new OrganizationSignedOut(ended, families));
    }
}

/// <summary>
/// FR-SES-013, AS-SES-27: a platform owner signs out everyone in another organization, for an incident in a tenant whose own administrators cannot act. A platform command: the target
/// comes from the route. Same effect, reason rule and response as <see cref="SignOutOrganizationCommand"/>; the record goes into the platform's trail and the tenant's.
/// </summary>
public sealed record SignOutTenantCommand(Guid TargetOrganizationId, string? Reason)
    : ICommand<OrganizationSignedOut>, IPermissionGuarded, IAuditedCommand<OrganizationSignedOut>, IRequiresStepUp, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => "session.revoke_tenant";

    string IAuditedCommand.AuditAction => "session.revoke_organization";

    AuditDetails IAuditedCommand<OrganizationSignedOut>.Audit(OrganizationSignedOut response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>
/// The tenant's trail of it: only an administrator acting on the platform may write into it, and only for an organization that exists, as for a legal hold, so that nobody can fill
/// another organization's trail.
/// </summary>
public sealed class SignOutTenantTrail(ICurrentActor actor, IOrganizationExistence organizations) : ISecondAuditTrail<SignOutTenantCommand>
{
    public async Task<OrganizationId?> FindAsync(SignOutTenantCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return actor.Actor.Type == "platform_admin" && await organizations.ExistsAsync(command.TargetOrganizationId, cancellationToken) ? new OrganizationId(command.TargetOrganizationId) : null;
    }
}

/// <summary>
/// The permission alone is not enough: the caller must act on the platform and hold <c>platform-owner</c> now, read from the role itself and not from the token. The Platform
/// Organization itself is signed out by its own route (the caller would end their own session), and an unknown organization answers 404.
/// </summary>
public sealed class SignOutTenantHandler(
    IPlatformCaller platform, IPlatformAdminRoleSource platformRoles, IOrganizationContextAccessor context, ICurrentActor actor, IOrganizationExistence organizations,
    IOrganizationSessionSignOut sessions, ITenantTokenSignOut tokens, IPlatformTrailAccess trail)
    : ICommandHandler<SignOutTenantCommand, OrganizationSignedOut>
{
    public async Task<Result<OrganizationSignedOut>> HandleAsync(SignOutTenantCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } caller || context.Current is not { } current
            || await platformRoles.RoleOfAsync(current.OrganizationId.Value, caller, cancellationToken) != "platform-owner")
        {
            return Result.Failure<OrganizationSignedOut>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (string.IsNullOrWhiteSpace(command.Reason) || command.Reason.Trim().Length > SignOutOrganizationCommand.MaxReasonLength)
        {
            return Result.Failure<OrganizationSignedOut>(Error.Validation("session.reason_required", $"A reason of 1 to {SignOutOrganizationCommand.MaxReasonLength} characters is required."));
        }

        if (command.TargetOrganizationId == current.OrganizationId.Value)
        {
            return Result.Failure<OrganizationSignedOut>(Error.Conflict("organization.platform_protected", "Use the sign-out of your own organization for the Platform Organization."));
        }

        if (!await organizations.ExistsAsync(command.TargetOrganizationId, cancellationToken))
        {
            return Result.Failure<OrganizationSignedOut>(Error.NotFound("organization.not_found", "No such organization."));
        }

        var ended = await sessions.SignOutAllAsync(command.TargetOrganizationId, cancellationToken);
        var families = await tokens.QueueSignOutAsync(command.TargetOrganizationId, cancellationToken);

        // Last, so that nothing above runs with the platform role: the two records that follow include one in the tenant's trail.
        await trail.EnterAsync(cancellationToken);
        return Result.Success(new OrganizationSignedOut(ended, families));
    }
}
