using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.Consent.Infrastructure;

/// <summary>Migrations of module 012 (schema <c>consent</c>).</summary>
public static class ConsentMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("consent", typeof(ConsentMigrations).Assembly, "Synvro.Modules.Consent.Infrastructure.Migrations.Sql");
}
