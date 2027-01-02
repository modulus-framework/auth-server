using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>The organization's own token lifetimes (<c>settings.tokens</c>). Read-only; fails closed on an unknown organization or an unreadable value.</summary>
public interface IOrganizationTokenPolicy
{
    Task<TokenLifetimes> ReadAsync(Guid organizationId, CancellationToken cancellationToken);
}
