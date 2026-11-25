using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.MfaTotp.Infrastructure;

/// <summary>Migrations of module 010 (schema <c>mfa</c>).</summary>
public static class MfaTotpMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("mfa", typeof(MfaTotpMigrations).Assembly, "Synvro.Modules.MfaTotp.Infrastructure.Migrations.Sql");
}
