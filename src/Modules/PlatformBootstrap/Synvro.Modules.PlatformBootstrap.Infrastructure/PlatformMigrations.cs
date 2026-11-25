using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

/// <summary>Migrations of module 002 (schema <c>platform</c>).</summary>
public static class PlatformMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("platform-bootstrap", typeof(PlatformMigrations).Assembly, "Synvro.Modules.PlatformBootstrap.Infrastructure.Migrations.Sql");
}
