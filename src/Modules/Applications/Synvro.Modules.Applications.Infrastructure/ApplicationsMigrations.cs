using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>Migrations of module 008 (schema <c>apps</c>).</summary>
public static class ApplicationsMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("applications", typeof(ApplicationsMigrations).Assembly, "Synvro.Modules.Applications.Infrastructure.Migrations.Sql");
}
