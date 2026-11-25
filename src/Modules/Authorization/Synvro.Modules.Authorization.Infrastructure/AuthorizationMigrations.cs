using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Migrations of module 013 (schema <c>authz</c>).</summary>
public static class AuthorizationMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("authorization", typeof(AuthorizationMigrations).Assembly, "Synvro.Modules.Authorization.Infrastructure.Migrations.Sql");
}
