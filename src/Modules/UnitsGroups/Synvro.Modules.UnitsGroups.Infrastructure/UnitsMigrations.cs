using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>Migrations of module 005 (schema <c>units</c>).</summary>
public static class UnitsMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("units", typeof(UnitsMigrations).Assembly, "Synvro.Modules.UnitsGroups.Infrastructure.Migrations.Sql");
}
