using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Domain;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Application.Admins;

internal static class AdminMapper
{
    public static PlatformAdminDto ToDto(PlatformAdmin a) => new(a.Id, a.UserRef, PlatformRoles.ToWire(a.Role), a.Status.ToString(), a.RowVersion, CreatedAt: a.CreatedAt);
}

/// <summary>FR-PLT-003: invite a platform administrator. Needs <c>platform.admin.manage</c>, step-up, is audited and idempotent.</summary>
public sealed record InvitePlatformAdminCommand(string? Email, string? Role, string? IdempotencyKey)
    : ICommand<PlatformAdminDto>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<PlatformAdminDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "platform.admin.manage";

    string IAuditedCommand.AuditAction => "platform.admin.invite";

    AuditDetails IAuditedCommand<PlatformAdminDto>.Audit(PlatformAdminDto response, OrganizationId? organization) => AuditDetails.On("user", response.UserRef, [response.Role]);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class InvitePlatformAdminHandler(
    IPlatformRepository repository,
    IEnumerable<IPlatformIdentityPort> identity,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<InvitePlatformAdminCommand, PlatformAdminDto>
{
    public async Task<Result<PlatformAdminDto>> HandleAsync(InvitePlatformAdminCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!PlatformRoles.TryParse(command.Role, out var role) || string.IsNullOrWhiteSpace(command.Email) || !command.Email.Contains('@', StringComparison.Ordinal) || command.Email.Length > 254)
        {
            return Result.Failure<PlatformAdminDto>(Error.Validation("platform.admin_invalid", "A valid email and one of the four platform roles are required."));
        }

        var port = identity.FirstOrDefault();
        var platformOrganization = await repository.PlatformOrganizationIdAsync(cancellationToken);
        if (port is null || platformOrganization is null)
        {
            return Result.Failure<PlatformAdminDto>(Error.Unavailable("platform.identity_unavailable", "The identity service is not available."));
        }

        var user = await port.InviteAsync(platformOrganization.Value, command.Email.Trim(), cancellationToken);
        if (user.IsFailure)
        {
            return Result.Failure<PlatformAdminDto>(user.Error);
        }

        var admin = PlatformAdmin.Invite(user.Value, role, actor.Actor.Id);
        await repository.AddAdminAsync(admin, cancellationToken);
        if (!await repository.SetInvitationAsync(admin.Id, command.Email.Trim(), Guid.CreateVersion7(), cancellationToken))
        {
            throw new InvalidOperationException("A new platform administrator could not be given an invitation.");
        }

        await Publish.InvitationAsync(outbox, admin.Id, platformOrganization.Value, correlation, actor, clock, cancellationToken);
        await Publish.ChangedAsync(outbox, admin, platformOrganization.Value, correlation, actor, clock, cancellationToken);
        return Result.Success(AdminMapper.ToDto(admin));
    }
}

/// <summary>
/// FR-PLT-003, AS-PLT-24: send an invited administrator's invitation again, to the same address. It decides who may become a platform administrator, so it needs what inviting
/// needs. The earlier link is dead when the command commits.
/// </summary>
public sealed record ResendPlatformAdminInvitationCommand(Guid AdminId) : ICommand<PlatformAdminDto>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<PlatformAdminDto>
{
    string IPermissionGuarded.Permission => "platform.admin.manage";

    string IAuditedCommand.AuditAction => "platform.admin.invitation.resend";

    AuditDetails IAuditedCommand<PlatformAdminDto>.Audit(PlatformAdminDto response, OrganizationId? organization) => AuditDetails.On("user", response.UserRef, [response.Role]);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class ResendPlatformAdminInvitationHandler(IPlatformRepository repository, IEventOutbox outbox, IClock clock, ICurrentActor actor, ICorrelationContext correlation)
    : ICommandHandler<ResendPlatformAdminInvitationCommand, PlatformAdminDto>
{
    public async Task<Result<PlatformAdminDto>> HandleAsync(ResendPlatformAdminInvitationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var admin = await repository.FindAdminAsync(command.AdminId, cancellationToken);
        if (admin is null)
        {
            return Result.Failure<PlatformAdminDto>(Error.NotFound("platform.admin_not_found", "No such administrator."));
        }

        if (admin.Status != PlatformAdminStatus.Invited)
        {
            return Result.Failure<PlatformAdminDto>(Error.Conflict("platform.admin_invalid_state", "Only an invited administrator can be sent an invitation."));
        }

        if (await repository.PlatformOrganizationIdAsync(cancellationToken) is not { } platformOrganization)
        {
            return Result.Failure<PlatformAdminDto>(Error.Unavailable("platform.not_set_up", "The platform has not been set up."));
        }

        if (!await repository.SetInvitationAsync(admin.Id, null, Guid.CreateVersion7(), cancellationToken))
        {
            return Result.Failure<PlatformAdminDto>(Error.Conflict("platform.admin_invitation_unavailable", "No address was recorded for this invitation, so it cannot be sent again."));
        }

        await Publish.InvitationAsync(outbox, admin.Id, platformOrganization, correlation, actor, clock, cancellationToken);
        return Result.Success(AdminMapper.ToDto(admin));
    }
}

/// <summary>FR-PLT-003: change the role of, or disable, a platform administrator. The last active owner can be neither demoted nor disabled (409 <c>owner.last_owner</c>).</summary>
public sealed record UpdatePlatformAdminCommand(Guid AdminId, string? Role, string? Status, int? IfMatch)
    : ICommand<PlatformAdminDto>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<PlatformAdminDto>
{
    string IPermissionGuarded.Permission => "platform.admin.manage";

    string IAuditedCommand.AuditAction => "platform.admin.update";

    AuditDetails IAuditedCommand<PlatformAdminDto>.Audit(PlatformAdminDto response, OrganizationId? organization) => AuditDetails.On("user", response.UserRef, [response.Role]);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class UpdatePlatformAdminHandler(
    IPlatformRepository repository,
    IOwnershipLock ownership,
    IEnumerable<IActiveUserDirectory> users,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<UpdatePlatformAdminCommand, PlatformAdminDto>
{
    public async Task<Result<PlatformAdminDto>> HandleAsync(UpdatePlatformAdminCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<PlatformAdminDto>(Error.Validation("platform.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        PlatformRole? newRole = null;
        if (command.Role is not null)
        {
            if (!PlatformRoles.TryParse(command.Role, out var parsed))
            {
                return Result.Failure<PlatformAdminDto>(Error.Validation("platform.admin_invalid", "Unknown platform role."));
            }

            newRole = parsed;
        }

        if (command.Status is not null and not "Disabled")
        {
            return Result.Failure<PlatformAdminDto>(Error.Validation("platform.admin_invalid", "The only status change allowed here is Disabled."));
        }

        if (newRole is null && command.Status is null)
        {
            return Result.Failure<PlatformAdminDto>(Error.Validation("platform.admin_invalid", "Nothing to change."));
        }

        // Lock first: two concurrent removals of the last two owners (here, by suspending a user, or both) must not both pass the check.
        await ownership.AcquireAsync(cancellationToken);
        var ownerRefs = await repository.ActiveOwnerUserRefsLockedAsync(cancellationToken);
        var admin = await repository.FindAdminAsync(command.AdminId, cancellationToken);
        if (admin is null)
        {
            return Result.Failure<PlatformAdminDto>(Error.NotFound("platform.admin_not_found", "No such administrator."));
        }

        // Administrators exist only after setup, so the platform organization is set; if it is not, the data is inconsistent and nothing is changed.
        if (await repository.PlatformOrganizationIdAsync(cancellationToken) is not { } platformOrganization)
        {
            return Result.Failure<PlatformAdminDto>(Error.Unavailable("platform.not_set_up", "The platform has not been set up."));
        }

        if (users.FirstOrDefault() is not { } directory)
        {
            return Result.Failure<PlatformAdminDto>(Error.Unavailable("owner.check_unavailable", "Ownership cannot be checked now, so nothing was changed."));
        }

        // The other platform owners who can sign in, plus this one: the domain refuses to demote or disable an owner when this is 1.
        var others = ownerRefs.Where(o => o != admin.UserRef).ToArray();
        var owners = (await directory.ActiveAmongAsync(platformOrganization, others, cancellationToken)).Count + 1;

        if (newRole is { } role)
        {
            var changed = admin.ChangeRole(role, owners);
            if (changed.IsFailure)
            {
                return Result.Failure<PlatformAdminDto>(changed.Error);
            }
        }

        if (command.Status is not null)
        {
            var disabled = admin.Disable(owners);
            if (disabled.IsFailure)
            {
                return Result.Failure<PlatformAdminDto>(disabled.Error);
            }
        }

        if (!await repository.UpdateAdminAsync(admin, expected, cancellationToken))
        {
            return Result.Failure<PlatformAdminDto>(Error.PreconditionFailed("concurrency.stale", "The administrator was changed by someone else; reload and retry."));
        }

        await Publish.ChangedAsync(outbox, admin, platformOrganization, correlation, actor, clock, cancellationToken);
        return Result.Success(AdminMapper.ToDto(admin));
    }
}

internal static class Publish
{
    public static Task InvitationAsync(IEventOutbox outbox, Guid adminId, Guid platformOrganization, ICorrelationContext correlation, ICurrentActor actor, IClock clock, CancellationToken ct) =>
        outbox.EnqueueAsync(
            EventEnvelope.Create(PlatformEventTypes.AdminInvitationRequested, new OrganizationId(platformOrganization), correlation.Id, actor.Actor, new PlatformAdminInvitationRequested(adminId), clock),
            ct);

    public static Task ChangedAsync(IEventOutbox outbox, PlatformAdmin admin, Guid platformOrganization, ICorrelationContext correlation, ICurrentActor actor, IClock clock, CancellationToken ct) =>
        outbox.EnqueueAsync(
            EventEnvelope.Create(
                PlatformEventTypes.AdminChanged,
                new OrganizationId(platformOrganization),
                correlation.Id,
                actor.Actor,
                new PlatformAdminChanged(admin.Id, admin.UserRef, PlatformRoles.ToWire(admin.Role), admin.Status.ToString()),
                clock),
            ct);
}

/// <summary>
/// Read side: platform administrators (<c>platform.admin.read</c>, platform callers only). The list belongs to the whole installation, and a tenant can assign built-in roles that carry the
/// permission (<c>auditor</c>), so the permission alone never opens it (AS-PLT-07).
/// </summary>
public sealed class PlatformAdminQueries(IPlatformRepository repository, IPermissionAuthorizer authorizer, IPlatformCaller platform, IUnitOfWork unitOfWork, IEnumerable<IPlatformIdentityPort> identity)
{
    public async Task<Result<IReadOnlyList<PlatformAdminDto>>> ListAsync(int? limit, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("platform.admin.read", cancellationToken) || !await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<IReadOnlyList<PlatformAdminDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        IReadOnlyList<PlatformAdminDto> admins;
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            admins = [.. (await repository.ListAdminsAsync(Math.Clamp(limit ?? 50, 1, 100), null, cancellationToken)).Select(AdminMapper.ToDto)];
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }

        if (identity.FirstOrDefault() is not { } directory)
        {
            return Result.Success(admins);
        }

        // A second transaction: the first one is in platform scope, and the users are read as the organization of the request.
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var emails = await directory.EmailsAsync([.. admins.Select(a => a.UserRef)], cancellationToken);
            return Result.Success<IReadOnlyList<PlatformAdminDto>>([.. admins.Select(a => a with { Email = emails.GetValueOrDefault(a.UserRef) })]);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
