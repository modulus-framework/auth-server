namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>Whether visitors may register themselves (<c>settings.registration.selfRegistration</c>, default no; never in the Platform Organization). Read-only, for module 004.</summary>
public interface IOrganizationRegistrationPolicy
{
    Task<bool> SelfRegistrationAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>Whether a confirmed registration waits for an administrator before it is <c>Active</c> (<c>settings.registration.requireApproval</c>, default no).</summary>
    Task<bool> RequiresApprovalAsync(Guid organizationId, CancellationToken cancellationToken);
}
