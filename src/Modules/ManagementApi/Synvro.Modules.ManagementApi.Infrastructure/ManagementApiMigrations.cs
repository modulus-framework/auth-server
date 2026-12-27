using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary>Migrations of module 016 (schema <c>api</c>).</summary>
public static class ManagementApiMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("api", typeof(ManagementApiMigrations).Assembly, "Synvro.Modules.ManagementApi.Infrastructure.Migrations.Sql");
}
