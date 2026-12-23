using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.UnitsGroups.Application;

/// <summary>A unit's own security policy. What applies to a person is this together with the policies above the unit, of their other units and of the organization.</summary>
public sealed record UnitPolicyDto(bool MfaRequired);

/// <summary>
/// FR-ORG-005, AS-ORG-07: replace a unit's policy. It only tightens: under an organization that requires MFA, a unit cannot say that it does not.
/// Only what is enforced is accepted; a session length or a list of methods is refused and not stored.
/// </summary>
public sealed record SetUnitPolicyCommand(Guid UnitId, bool? MfaRequired, int? SessionMaxMinutes = null, IReadOnlyList<string>? AllowedAuthMethods = null)
    : ICommand<UnitPolicyDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<UnitPolicyDto>
{
    string IPermissionGuarded.Permission => "unit.policy.manage";

    string IAuditedCommand.AuditAction => "unit.policy.update";

    AuditDetails IAuditedCommand<UnitPolicyDto>.Audit(UnitPolicyDto response, OrganizationId? organization) => AuditDetails.On("unit", UnitId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("unit", UnitId);
}

public sealed class SetUnitPolicyHandler(IUnitStore units, IOrganizationContextAccessor context, IOrganizationAuthPolicy? organizationPolicy = null) : ICommandHandler<SetUnitPolicyCommand, UnitPolicyDto>
{
    public async Task<Result<UnitPolicyDto>> HandleAsync(SetUnitPolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (await units.FindAsync(command.UnitId, forUpdate: true, cancellationToken) is null)
        {
            return Result.Failure<UnitPolicyDto>(UnitErrors.NotFound);
        }

        if (command.SessionMaxMinutes is not null || command.AllowedAuthMethods is not null)
        {
            return Result.Failure<UnitPolicyDto>(Error.Validation("unit.policy_not_supported", "Only mfaRequired can be set for a unit; session length and allowed methods are not supported yet."));
        }

        if (command.MfaRequired == false && organizationPolicy is not null && await organizationPolicy.IsMfaRequiredAsync(organization, cancellationToken))
        {
            return Result.Failure<UnitPolicyDto>(Error.Validation("unit.policy_weaker", "The organization requires MFA; a unit cannot lift that."));
        }

        var required = command.MfaRequired == true;
        await units.SetPolicyAsync(command.UnitId, required, cancellationToken);
        return Result.Success(new UnitPolicyDto(required));
    }
}
