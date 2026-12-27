using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.Modules.ManagementApi.Application;

namespace Synvro.Modules.ManagementApi.Infrastructure;

public static class ManagementApiExtensions
{
    /// <summary>Registers module 016 (requires <c>AddSynvroPersistence</c> and <c>AddSynvroCommands</c>). <paramref name="kvMount"/> is the OpenBao mount the secret references name.</summary>
    public static IServiceCollection AddManagementApiModule(this IServiceCollection services, string kvMount)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(ManagementApiMigrations.Source);
        services.AddSingleton(ManagementApiErasure.Step);
        services.AddSingleton(new WebhookSecretMount(kvMount));
        services.AddSingleton<IWebhookSecrets>(sp => new VaultWebhookSecrets(sp.GetRequiredService<WebhookSecretMount>(), sp.GetService<ISecretVault>()));
        services.AddSingleton<IWebhookDestinations, PublicWebhookDestinations>();
        services.AddScoped<IWebhookStore, PostgresWebhookStore>();
        services.AddScoped<WebhookQueries>();
        services.AddScoped<ICommandHandler<CreateWebhookCommand, WebhookDto>, CreateWebhookHandler>();
        services.AddScoped<ICommandHandler<UpdateWebhookCommand, WebhookDto>, UpdateWebhookHandler>();
        services.AddScoped<ICommandHandler<DeleteWebhookCommand, WebhookDto>, DeleteWebhookHandler>();
        services.AddScoped<ICommandHandler<RotateWebhookSecretCommand, WebhookDto>, RotateWebhookSecretHandler>();
        return services;
    }
}
