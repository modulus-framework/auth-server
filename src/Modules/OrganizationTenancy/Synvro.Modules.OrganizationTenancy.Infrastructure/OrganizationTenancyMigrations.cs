using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure;

/// <summary>Migrations of module 001 (schema <c>organizations</c>).</summary>
public static class OrganizationTenancyMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("organization-tenancy", typeof(OrganizationTenancyMigrations).Assembly, "Synvro.Modules.OrganizationTenancy.Infrastructure.Migrations.Sql");
}
