using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Migrations;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>
/// Module 015 (schema <c>audit</c>). The store is filled by the database itself: a deferred trigger on <c>core.outbox_messages</c> appends every audit record of a transaction to its
/// hash chain as that transaction commits, whichever module wrote it, so no writer can leave it out and a change without its record cannot commit (Constitution V, ADR-010).
/// </summary>
public static class AuditMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("audit", typeof(AuditMigrations).Assembly, "Synvro.Modules.Audit.Infrastructure.Migrations.Sql");
}

public static class AuditExtensions
{
    /// <summary>Registers module 015 in the web host: its migrations, so that readiness waits for the audit store, the search and the integrity check. Needs <c>AddSynvroPersistence</c> and the command bus.</summary>
    public static IServiceCollection AddAuditModule(this IServiceCollection services, AuditAnchorOptions anchors)
    {
        services.AddSingleton(AuditPersonalData.Step);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(anchors);
        services.AddSingleton(AuditMigrations.Source);
        services.AddScoped<IAuditChainStore>(sp => new PostgresAuditChainStore(sp.GetRequiredService<IDbSession>(), sp.GetRequiredService<PlatformScope>()));
        services.AddSingleton<IAnchorReader>(sp => new AnchorFolder(anchors, sp.GetRequiredService<ILogger<AuditAnchorExporter>>()));
        services.AddScoped<ICommandHandler<VerifyAuditChainCommand, VerifyResultDto>, VerifyAuditChainHandler>();
        services.AddScoped<IAuditEventReader>(sp => new PostgresAuditEventReader(sp.GetRequiredService<IDbSession>()));
        services.AddScoped<AuditEventQueries>();
        services.AddScoped<ISecurityEventReader>(sp => new PostgresSecurityEventReader(sp.GetRequiredService<IDbSession>()));
        services.AddScoped<SecurityEventQueries>();
        services.AddScoped<AuditExportQueries>();
        services.AddScoped<AuditRetentionQueries>();
        services.AddScoped<IAuditRetentionStore>(sp => new PostgresAuditRetentionStore(sp.GetRequiredService<IDbSession>()));
        services.AddScoped<ICommandHandler<ReplaceRetentionPolicyCommand, RetentionPolicyDto>, ReplaceRetentionPolicyHandler>();
        services.AddScoped<IAuditExportStore>(sp => new PostgresAuditExportStore(sp.GetRequiredService<IDbSession>()));
        services.AddScoped<ICommandHandler<RequestAuditExportCommand, ExportJobDto>, RequestAuditExportHandler>();
        services.AddScoped<ICommandHandler<DownloadAuditExportCommand, ExportFile>, DownloadAuditExportHandler>();
        // Here and not with the Worker's jobs: the builder is an outbox consumer, and only the host that runs the dispatcher (this one) ever calls one.
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer>(sp => new AuditExportConsumer(sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), TimeProvider.System));
        services.AddScoped<IOwnSignInHistory, OwnSignInHistory>();
        services.AddScoped<IUserAuditTrail, UserAuditTrail>();
        return services;
    }

    /// <summary>
    /// The Worker's audit jobs: the daily anchor export, the hourly integrity check and the hourly deletion of client addresses past their period, with their metrics. Needs
    /// <c>AddSynvroPersistence</c>. <paramref name="retentionConnectionString"/> signs in as <c>synvro_retention</c> and is used by the deletion alone.
    /// </summary>
    public static IServiceCollection AddAuditJobs(this IServiceCollection services, AuditAnchorOptions anchors, string retentionConnectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(anchors);
        ArgumentException.ThrowIfNullOrWhiteSpace(retentionConnectionString);
        services.AddSingleton(anchors);
        services.AddSingleton(sp => new AuditAnchorExporter(
            sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), anchors, TimeProvider.System, sp.GetRequiredService<ILogger<AuditAnchorExporter>>()));
        services.AddHostedService<AuditAnchorService>();
        services.TryAddSingleton<AuditMetrics>();
        services.AddSingleton(sp => new AuditIntegrityCheck(
            sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), anchors, sp.GetRequiredService<AuditMetrics>(), TimeProvider.System, sp.GetRequiredService<ILogger<AuditIntegrityCheck>>()));
        services.AddHostedService<AuditIntegrityService>();
        services.AddValidatedOptions<ClientAddressRetentionOptions>(ClientAddressRetentionOptions.Section);
        // Its own pool, under a key, so that nothing else can be handed the retention connection by asking for a data source.
        services.AddKeyedSingleton(ClientAddressRetentionOptions.Section, (_, _) => Npgsql.NpgsqlDataSource.Create(retentionConnectionString));
        services.AddSingleton(sp => new ClientAddressRetention(
            sp.GetRequiredKeyedService<Npgsql.NpgsqlDataSource>(ClientAddressRetentionOptions.Section), sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ClientAddressRetentionOptions>>().Value,
            sp.GetRequiredService<AuditMetrics>(), TimeProvider.System, sp.GetRequiredService<ILogger<ClientAddressRetention>>()));
        services.AddHostedService<ClientAddressRetentionService>();
        services.AddSingleton(sp => new AuditExportExpiry(sp.GetRequiredKeyedService<Npgsql.NpgsqlDataSource>(ClientAddressRetentionOptions.Section)));
        services.AddHostedService<AuditExportExpiryService>();
        services.AddSingleton(sp => new AuditRetention(sp.GetRequiredKeyedService<Npgsql.NpgsqlDataSource>(ClientAddressRetentionOptions.Section), sp.GetRequiredService<ILogger<AuditRetention>>()));
        services.AddHostedService<AuditRetentionService>();
        return services;
    }
}
