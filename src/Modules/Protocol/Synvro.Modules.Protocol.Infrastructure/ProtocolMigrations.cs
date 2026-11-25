using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Migrations of module 007 (schema <c>protocol</c>).</summary>
public static class ProtocolMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("protocol", typeof(ProtocolMigrations).Assembly, "Synvro.Modules.Protocol.Infrastructure.Migrations.Sql");
}
