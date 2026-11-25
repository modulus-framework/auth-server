using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.Sessions.Infrastructure;

/// <summary>Migrations of module 011 (schema <c>sessions</c>).</summary>
public static class SessionsMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("sessions", typeof(SessionsMigrations).Assembly, "Synvro.Modules.Sessions.Infrastructure.Migrations.Sql");
}
