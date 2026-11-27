using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Migrations;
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
    /// <summary>Registers module 015 in the web host: its migrations, so that readiness waits for the audit store, and the integrity check. Needs <c>AddSynvroPersistence</c> and the command bus.</summary>
    public static IServiceCollection AddAuditModule(this IServiceCollection services, AuditAnchorOptions anchors)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(anchors);
        services.AddSingleton(AuditMigrations.Source);
        services.AddScoped<IAuditChainStore, PostgresAuditChainStore>();
        services.AddSingleton<IAnchorReader>(sp => new AnchorFolder(anchors, sp.GetRequiredService<ILogger<AuditAnchorExporter>>()));
        services.AddScoped<ICommandHandler<VerifyAuditChainCommand, VerifyResultDto>, VerifyAuditChainHandler>();
        return services;
    }

    /// <summary>The Worker's daily anchor export. Needs <c>AddSynvroPersistence</c>.</summary>
    public static IServiceCollection AddAuditAnchorExport(this IServiceCollection services, AuditAnchorOptions anchors)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(anchors);
        services.AddSingleton(anchors);
        services.AddSingleton(sp => new AuditAnchorExporter(
            sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), anchors, TimeProvider.System, sp.GetRequiredService<ILogger<AuditAnchorExporter>>()));
        services.AddHostedService<AuditAnchorService>();
        return services;
    }
}
