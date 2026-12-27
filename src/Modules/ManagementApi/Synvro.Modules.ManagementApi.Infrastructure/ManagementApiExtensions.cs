using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.Modules.ManagementApi.Application;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Reports;
using Synvro.Modules.ManagementApi.Domain;

namespace Synvro.Modules.ManagementApi.Infrastructure;

public static class ManagementApiExtensions
{
    /// <summary>
    /// Report jobs (FR-API-007): store, commands and the builder, which is an outbox consumer and so belongs to the host that dispatches the outbox. The reports themselves are the
    /// <c>IReportGenerator</c>s that the modules owning the data register.
    /// </summary>
    public static IServiceCollection AddReports(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IReportStore, PostgresReportStore>();
        services.AddScoped<ReportQueries>();
        services.AddScoped<ICommandHandler<RequestReportCommand, ReportDto>, RequestReportHandler>();
        services.AddScoped<ICommandHandler<DownloadReportCommand, ReportFile>, DownloadReportHandler>();
        services.AddScoped<IIntegrationEventConsumer>(sp => new ReportBuilder(sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), sp.GetServices<IReportGenerator>(), TimeProvider.System));
        return services;
    }

    /// <summary>The Worker's hourly removal of report files past their period. <paramref name="retentionConnectionString"/> signs in as <c>synvro_retention</c> and is used by this alone.</summary>
    public static IServiceCollection AddReportExpiry(this IServiceCollection services, string retentionConnectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(retentionConnectionString);
        services.AddKeyedSingleton("api.reports", (_, _) => Npgsql.NpgsqlDataSource.Create(retentionConnectionString));
        services.AddSingleton(sp => new ReportExpiry(sp.GetRequiredKeyedService<Npgsql.NpgsqlDataSource>("api.reports")));
        services.AddHostedService<ReportExpiryService>();
        return services;
    }

    /// <summary>The Worker's part: the sender of queued deliveries.</summary>
    public static IServiceCollection AddWebhookDelivery(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<PostgresWebhookSendStore>();
        services.AddHostedService<WebhookDeliveryService>();
        return services;
    }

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
        services.AddScoped<IWebhookDeliveryStore, PostgresWebhookDeliveryStore>();
        services.AddScoped<ICommandHandler<TestWebhookCommand, WebhookDeliveryDto>, TestWebhookHandler>();
        services.AddScoped<ICommandHandler<ReplayWebhookDeliveryCommand, WebhookDeliveryDto>, ReplayWebhookDeliveryHandler>();
        services.AddReports();
        services.AddSingleton<PostgresWebhookSendStore>();
        foreach (var type in WebhookRules.Events)
        {
            services.AddScoped<IIntegrationEventConsumer>(sp => new WebhookFanOut(type, sp.GetRequiredService<PostgresWebhookSendStore>()));
        }

        return services;
    }
}
