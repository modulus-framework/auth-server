using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Application.Erasure;

/// <summary>FR-RLM-011: a platform owner puts an organization under legal hold. A platform command: the target comes from the route. The reason is in no event, audit record or log.</summary>
public sealed record SetLegalHoldCommand(Guid TargetOrganizationId, string? Reason)
    : ICommand<LegalHoldDto>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<LegalHoldDto>, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => LegalHoldRules.Permission;

    string IAuditedCommand.AuditAction => "organization.legal_hold.set";

    AuditDetails IAuditedCommand<LegalHoldDto>.Audit(LegalHoldDto response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>FR-RLM-011: a platform owner releases the hold.</summary>
public sealed record ReleaseLegalHoldCommand(Guid TargetOrganizationId, string? Reason)
    : ICommand<LegalHoldDto>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<LegalHoldDto>, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => LegalHoldRules.Permission;

    string IAuditedCommand.AuditAction => "organization.legal_hold.release";

    AuditDetails IAuditedCommand<LegalHoldDto>.Audit(LegalHoldDto response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

internal static class LegalHoldRules
{
    public const string Permission = "organization.legal_hold.manage";

    public static Error NotAllowed() => Error.Forbidden("authz.denied", "You are not allowed to perform this action.");

    public static Error NoOrganization() => Error.NotFound("organization.not_found", "No such organization.");

    public static LegalHoldDto ToDto(Organization organization) => new(organization.LegalHoldReason is not null, organization.LegalHoldReason);
}

/// <summary>The organization's trail of a hold. As for owner recovery: only an administrator acting on the platform may write into it, and only when it exists.</summary>
public sealed class LegalHoldTrail(ICurrentActor actor, IOwnerRecoveryParties parties) : ISecondAuditTrail<SetLegalHoldCommand>, ISecondAuditTrail<ReleaseLegalHoldCommand>
{
    public Task<OrganizationId?> FindAsync(SetLegalHoldCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return FindAsync(command.TargetOrganizationId, cancellationToken);
    }

    public Task<OrganizationId?> FindAsync(ReleaseLegalHoldCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return FindAsync(command.TargetOrganizationId, cancellationToken);
    }

    private async Task<OrganizationId?> FindAsync(Guid target, CancellationToken cancellationToken) =>
        actor.Actor.Type == "platform_admin" && await parties.OrganizationExistsAsync(target, cancellationToken) ? new OrganizationId(target) : null;
}

/// <summary>
/// What setting and releasing share. The permission alone is not enough: the caller must act on the platform and hold <c>platform-owner</c> now, read from the role itself and not from
/// the token. The organization row is locked, so that a hold and the start of erasure cannot overtake each other.
/// </summary>
public sealed class LegalHoldChange(
    IOrganizationRepository organizations, IPlatformCaller platform, IPlatformAdminRoleSource platformRoles, IOrganizationContextAccessor context, ICurrentActor actor)
{
    public async Task<Result<LegalHoldDto>> ApplyAsync(Guid target, Func<Organization, Result> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } caller || context.Current is not { } current
            || await platformRoles.RoleOfAsync(current.OrganizationId.Value, caller, cancellationToken) != "platform-owner")
        {
            return Result.Failure<LegalHoldDto>(LegalHoldRules.NotAllowed());
        }

        var organization = await organizations.LockAsync(new OrganizationId(target), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<LegalHoldDto>(LegalHoldRules.NoOrganization());
        }

        if (organization.Slug.Value == Create.OrganizationCreator.PlatformSlug)
        {
            return Result.Failure<LegalHoldDto>(Error.Conflict("organization.platform_protected", "The Platform Organization is never erased and takes no legal hold."));
        }

        var changed = change(organization);
        if (changed.IsFailure)
        {
            return Result.Failure<LegalHoldDto>(changed.Error);
        }

        await organizations.UpdateLegalHoldAsync(organization, cancellationToken);
        return Result.Success(LegalHoldRules.ToDto(organization));
    }
}

public sealed class SetLegalHoldHandler(LegalHoldChange holds, IClock clock) : ICommandHandler<SetLegalHoldCommand, LegalHoldDto>
{
    public Task<Result<LegalHoldDto>> HandleAsync(SetLegalHoldCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return holds.ApplyAsync(command.TargetOrganizationId, o => o.SetLegalHold(command.Reason, clock.UtcNow), cancellationToken);
    }
}

public sealed class ReleaseLegalHoldHandler(LegalHoldChange holds, IClock clock) : ICommandHandler<ReleaseLegalHoldCommand, LegalHoldDto>
{
    public Task<Result<LegalHoldDto>> HandleAsync(ReleaseLegalHoldCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return holds.ApplyAsync(command.TargetOrganizationId, o => o.ReleaseLegalHold(command.Reason, clock.UtcNow), cancellationToken);
    }
}

/// <summary>For platform callers only. <c>organization.read</c> is also held by tenant roles, so the permission is never enough here.</summary>
public sealed class LegalHoldQueries(IOrganizationRepository organizations, IPermissionAuthorizer authorizer, IPlatformCaller platform, IUnitOfWork unitOfWork)
{
    public async Task<Result<LegalHoldDto>> GetAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("organization.read", cancellationToken) || !await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<LegalHoldDto>(LegalHoldRules.NotAllowed());
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var organization = await organizations.FindAsync(new OrganizationId(organizationId), cancellationToken);
            return organization is null ? Result.Failure<LegalHoldDto>(LegalHoldRules.NoOrganization()) : Result.Success(LegalHoldRules.ToDto(organization));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
