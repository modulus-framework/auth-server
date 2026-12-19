using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure.Stores;

/// <inheritdoc cref="ITenantTokenSignOut"/>
/// <remarks>
/// A scope of its own whose organization context is the target's, so the protocol store's connections carry the target's <c>app.organization_id</c> (row-level security) and the logout
/// tokens name the target's issuer. The request's own scope, and its organization, are left as they were.
/// </remarks>
public sealed class TenantTokenSignOut(IServiceScopeFactory scopes, IOrganizationIssuers issuers) : ITenantTokenSignOut
{
    public async Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        if (await issuers.FindActiveAsync(organizationId, cancellationToken) is not { } issuer)
        {
            return 0;
        }

        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new TargetOrganization(new OrganizationId(organizationId), issuer));
        return await scope.ServiceProvider.GetRequiredService<IOrganizationTokenRevoker>().QueueSignOutAsync(organizationId, cancellationToken);
    }
}

/// <summary>Another organization's context, for work done on its behalf outside its requests.</summary>
internal sealed record TargetOrganization(OrganizationId OrganizationId, Uri Issuer) : IOrganizationContext
{
    public string Slug => "sign-out";
}
