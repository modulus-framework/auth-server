using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Health;
using Synvro.BuildingBlocks.Infrastructure.Migrations;
using Synvro.BuildingBlocks.Infrastructure.Persistence;

namespace Synvro.BuildingBlocks.Infrastructure;

public static class PlatformDependenciesExtensions
{
    /// <summary>
    /// Validated settings (fail fast) and the readiness components for PostgreSQL, Valkey, OpenBao and migrations (FR-FND-002, FR-FND-005).
    /// </summary>
    public static IServiceCollection AddSynvroPlatformDependencies(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddValidatedOptions<DatabaseSettings>("Database");
        services.AddValidatedOptions<ValkeySettings>("Valkey");
        services.AddValidatedOptions<OpenBaoSettings>("OpenBao");
        services.AddSynvroHealth();

        services.AddHttpClient("openbao").ConfigureHttpClient((sp, client) =>
        {
            client.BaseAddress = new Uri(sp.GetRequiredService<IOptions<OpenBaoSettings>>().Value.Address);
            client.Timeout = TimeSpan.FromSeconds(5);
        });

        services.AddSingleton(CoreMigrations.Source);
        services.AddSingleton(CoreErasure.Step);
        services.AddSingleton<IHealthComponent>(sp => new PostgresHealthComponent(sp.GetRequiredService<IOptions<DatabaseSettings>>().Value.ConnectionString));
        services.AddSingleton<IHealthComponent>(sp =>
        {
            var valkey = sp.GetRequiredService<IOptions<ValkeySettings>>().Value;
            return new ValkeyHealthComponent(valkey.Host, valkey.Port, valkey.Password);
        });
        services.AddSingleton<IHealthComponent>(sp => new OpenBaoHealthComponent(sp.GetRequiredService<IHttpClientFactory>().CreateClient("openbao")));
        services.AddSingleton<IPendingMigrationsProbe>(sp =>
            new PendingMigrationsProbe(sp.GetRequiredService<IOptions<DatabaseSettings>>().Value.ConnectionString, sp.GetServices<IMigrationSource>()));
        services.AddSingleton<IHealthComponent>(sp => new MigrationsHealthComponent(sp.GetRequiredService<IPendingMigrationsProbe>()));
        return services;
    }
}
