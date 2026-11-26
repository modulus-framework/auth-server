using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Infrastructure.Migrations;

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
    /// <summary>Registers module 015's migrations, so that readiness waits for the audit store.</summary>
    public static IServiceCollection AddAuditModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(AuditMigrations.Source);
        return services;
    }
}
