using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Bootstrap-only role grant for a client (the first admin client). Only built-in organization roles are accepted; platform roles stay with platform administrators. The client is recorded as its own grantor.</summary>
public sealed class BootstrapRolePort(IServiceScopeFactory scopes) : IBootstrapRolePort
{
    public async Task AssignClientRoleAsync(Guid organizationId, Guid applicationId, string roleRef, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roleRef);
        if (roleRef.StartsWith("platform-", StringComparison.Ordinal) || !PermissionCatalogue.BuiltInRolePermissions.ContainsKey(roleRef))
        {
            throw new ArgumentException("Only built-in organization roles can be granted at bootstrap.", nameof(roleRef));
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IOrganizationContextSetter>().Set(new EventOrganizationContext(new OrganizationId(organizationId)));
        var unit = services.GetRequiredService<IUnitOfWork>();
        await unit.BeginAsync(cancellationToken);
        try
        {
            await services.GetRequiredService<IRoleWriter>().AssignAsync(organizationId, "client", applicationId, roleRef, applicationId, cancellationToken);
            await unit.CommitAsync(cancellationToken);
        }
        catch
        {
            await unit.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
