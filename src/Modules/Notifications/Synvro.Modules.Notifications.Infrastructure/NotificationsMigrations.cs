using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>Migrations of module 003 (schema <c>notify</c>).</summary>
public static class NotificationsMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("notify", typeof(NotificationsMigrations).Assembly, "Synvro.Modules.Notifications.Infrastructure.Migrations.Sql");
}
