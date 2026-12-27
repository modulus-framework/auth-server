using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Migrations;
using Synvro.Modules.OidcFederation.Application;
using Synvro.Modules.OidcFederation.Contracts;

namespace Synvro.Modules.OidcFederation.Infrastructure;

/// <summary>Migrations of module 014 (schema <c>federation</c>).</summary>
public static class FederationMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("federation", typeof(FederationMigrations).Assembly, "Synvro.Modules.OidcFederation.Infrastructure.Migrations.Sql");
}

/// <summary>Module 014's data step of the erasure of an organization (FR-RLM-010). The secrets go with the organization's OpenBao folder.</summary>
public static class FederationErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("federation", [new("federation.idp_mappers", ["id"]), new("federation.sign_in_states", ["id"]), new("federation.external_accounts", ["id"]), new("federation.identity_providers", ["id"])]);
}

public static class FederationExtensions
{
    /// <summary>Registers module 014 (requires <c>AddSynvroPersistence</c> and <c>AddSynvroCommands</c>). <paramref name="kvMount"/> is the OpenBao mount the secret references name.</summary>
    public static IServiceCollection AddOidcFederationModule(this IServiceCollection services, bool allowPrivateNetworks, string kvMount)
    {
        services.AddSingleton(FederationReports.List);
        ArgumentNullException.ThrowIfNull(services);
        services.Configure<FederationOptions>(o => o.AllowPrivateNetworks = allowPrivateNetworks);
        services.AddSingleton(FederationMigrations.Source);
        services.AddSingleton(FederationErasure.Step);
        services.AddHttpClient(ProviderDiscovery.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = (context, ct) => SsrfGuard.ConnectAsync(context, sp.GetRequiredService<IOptions<FederationOptions>>().Value.AllowPrivateNetworks, ct),
            });
        services.AddSingleton<IProviderDiscovery, ProviderDiscovery>();
        services.AddSingleton(new ProviderSecretMount(kvMount));
        services.AddSingleton<IProviderSecrets>(sp => new VaultProviderSecrets(sp.GetRequiredService<ProviderSecretMount>(), sp.GetService<ISecretVault>()));
        services.AddScoped<IProviderStore, PostgresProviderStore>();
        services.AddScoped<ProviderQueries>();
        services.AddScoped<ICommandHandler<PutMappersCommand, MappersDto>, PutMappersHandler>();
        services.AddScoped<LinkQueries>();
        services.AddScoped<ICommandHandler<UnlinkAccountCommand, LinkedAccount>, UnlinkAccountHandler>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ProviderKeyCache>();
        services.AddSingleton<IProviderClient>(sp => new ProviderClient(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ProviderKeyCache>(),
            sp.GetRequiredService<ILogger<ProviderClient>>(), sp.GetService<ISecretResolver>()));
        services.AddScoped<ISignInStore, PostgresSignInStore>();
        services.AddScoped<IFederatedSignIn, FederatedSignInService>();
        services.AddScoped<LinkRemoval>();
        services.AddScoped<IAccountLinks, AccountLinks>();
        services.AddScoped<ICommandHandler<CreateProviderCommand, IdentityProviderDto>, CreateProviderHandler>();
        services.AddScoped<ICommandHandler<UpdateProviderCommand, IdentityProviderDto>, UpdateProviderHandler>();
        services.AddScoped<ICommandHandler<DeleteProviderCommand, IdentityProviderDto>, DeleteProviderHandler>();
        services.AddScoped<ICommandHandler<DiscoverProviderCommand, DiscoverResultDto>, DiscoverProviderHandler>();
        return services;
    }
}
