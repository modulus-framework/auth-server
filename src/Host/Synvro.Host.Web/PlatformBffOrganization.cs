using Synvro.Bff;
using Synvro.Modules.PlatformBootstrap.Application;

namespace Synvro.Host.Web;

/// <summary>Tells the Console which organization is the platform's.</summary>
internal sealed class PlatformBffOrganization(IServiceScopeFactory scopes) : IBffOrganization
{
    public async Task<Guid?> IdAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlatformDirectory>().PlatformOrganizationIdAsync(cancellationToken);
    }
}
