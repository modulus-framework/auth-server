using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>The worker job (FR-KEY-003): every minute, for every organization, create the first key, rotate by age and retire keys after the overlap. A failure in one organization never blocks the others.</summary>
internal sealed partial class KeyMaintenanceService(KeyService keys, IOrganizationLister organizations, KeyAgeMetrics metrics, ILogger<KeyMaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                foreach (var organization in await organizations.ListIdsAsync(stoppingToken))
                {
                    try
                    {
                        await keys.MaintainAsync(organization, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        metrics.MaintenanceFailed();
                        LogFailed(logger, organization, ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                metrics.MaintenanceFailed();
                LogRunFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 40, Level = LogLevel.Warning, Message = "Key maintenance failed for organization {OrganizationId}: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, Guid organizationId, string errorType);

    [LoggerMessage(EventId = 41, Level = LogLevel.Error, Message = "Key maintenance run failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}

public static class KeyLifecycleExtensions
{
    private const string OpenBaoClient = "openbao-keys";

    /// <summary>Registers module 006: migrations, the store, the OpenBao backend and the directory module 007 reads. Needs <c>AddSynvroPersistence</c>. Use <see cref="AddKeyMaintenanceJob"/> in the worker.</summary>
    public static IServiceCollection AddKeyLifecycleModule(this IServiceCollection services, OpenBaoOptions openBao, KeyPolicy? policy = null)
    {
        services.AddSingleton(KeyReports.List);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(openBao);
        openBao.Validate();

        services.AddSingleton(KeysMigrations.Source);
        services.AddSingleton(KeyRecordsErasure.Step);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(openBao);
        services.AddSingleton(policy ?? KeyPolicy.Default);
        services.AddHttpClient(OpenBaoClient, client =>
        {
            client.BaseAddress = new Uri(openBao.Address.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(openBao.TimeoutSeconds);
        });
        services.AddSingleton(sp => new OpenBaoTokenSource(() => sp.GetRequiredService<IHttpClientFactory>().CreateClient(OpenBaoClient), openBao, sp.GetRequiredService<TimeProvider>()));
        // Reads secret references (bao://), for example an organization's SMTP password in the worker. What a host may actually read is decided by its OpenBao policy.
        services.TryAddSingleton<Synvro.BuildingBlocks.Infrastructure.Configuration.ISecretResolver>(sp => new Synvro.BuildingBlocks.Infrastructure.Configuration.OpenBaoSecretResolver(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(OpenBaoClient), sp.GetRequiredService<OpenBaoTokenSource>().GetToken, sp.GetRequiredService<OpenBaoTokenSource>().Refused));
        services.AddHttpClient<OpenBaoTransit>(client =>
        {
            client.BaseAddress = new Uri(openBao.Address.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(openBao.TimeoutSeconds);
        });
        services.AddSingleton<IKeyBackend>(sp => sp.GetRequiredService<OpenBaoTransit>());
        services.AddHttpClient<OpenBaoKvVault>(client =>
        {
            client.BaseAddress = new Uri(openBao.Address.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(openBao.TimeoutSeconds);
        });
        services.AddSingleton<Synvro.BuildingBlocks.Application.Secrets.ISecretVault>(sp => sp.GetRequiredService<OpenBaoKvVault>());
        services.AddSingleton<IKeyStore, PostgresKeyStore>();
        services.AddSingleton<KeyService>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, KeysProvisioningConsumer>();
        services.AddSingleton<IKeyDirectory, KeyDirectory>();
        services.AddScoped<IKeyActivation, SessionKeyActivation>();
        services.AddScoped<IPlatformKeyRevocation, PlatformKeyRevocation>();
        services.AddScoped<IPlatformKeyAccess, PlatformKeyAccess>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ISecondAuditTrail<RevokeTenantKeyCommand>, RevokeTenantKeyTrail>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICommandHandler<RevokeTenantKeyCommand, KeyVersionDto>, RevokeTenantKeyHandler>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ISecondAuditTrail<ListTenantKeysCommand>, ListTenantKeysTrail>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICommandHandler<ListTenantKeysCommand, IReadOnlyList<TenantKeyVersionDto>>, ListTenantKeysHandler>();
        services.AddScoped<KeyQueries>();
        services.AddScoped<KeyRevoker>();
        services.AddScoped<PlatformKeyRequestQueries>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICommandHandler<CancelPlatformKeyRevocationCommand, CancelledPlatformKeyRequest>, CancelPlatformKeyRevocationHandler>();
        services.AddScoped<PlatformKeyOwnerCheck>();
        services.AddScoped<IPlatformKeyApprovals, SessionPlatformKeyApprovals>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICommandHandler<RequestPlatformKeyRevocationCommand, PlatformKeyApprovalDto>, RequestPlatformKeyRevocationHandler>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICommandHandler<ApprovePlatformKeyRevocationCommand, KeyVersionDto>, ApprovePlatformKeyRevocationHandler>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICommandHandler<RotateKeysCommand, KeyVersionDto>, RotateKeysHandler>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICommandHandler<RevokeKeyCommand, KeyVersionDto>, RevokeKeyHandler>();
        return services;
    }

    /// <summary>The Worker's key maintenance, and its watch over key age (FR-OPS-003). Needs <see cref="AddKeyLifecycleModule"/>.</summary>
    public static IServiceCollection AddKeyMaintenanceJob(this IServiceCollection services)
    {
        services.AddSingleton<KeyAgeMetrics>();
        services.AddSingleton(sp => new KeyAgeWatch(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<KeyPolicy>(), sp.GetRequiredService<KeyAgeMetrics>(), sp.GetRequiredService<TimeProvider>()));
        services.AddHostedService<KeyAgeWatchService>();
        return services.AddHostedService<KeyMaintenanceService>();
    }
}
