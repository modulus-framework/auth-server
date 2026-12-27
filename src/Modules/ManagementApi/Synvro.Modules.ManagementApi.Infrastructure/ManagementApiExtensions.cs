using Microsoft.Extensions.DependencyInjection;

namespace Synvro.Modules.ManagementApi.Infrastructure;

public static class ManagementApiExtensions
{
    /// <summary>Registers module 016 (requires <c>AddSynvroPersistence</c>).</summary>
    public static IServiceCollection AddManagementApiModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(ManagementApiMigrations.Source);
        services.AddSingleton(ManagementApiErasure.Step);
        return services;
    }
}
