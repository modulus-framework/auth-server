using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>Migrations of module 006 (schema <c>keys</c>).</summary>
public static class KeysMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("keys", typeof(KeysMigrations).Assembly, "Synvro.Modules.KeyLifecycle.Infrastructure.Migrations.Sql");
}
