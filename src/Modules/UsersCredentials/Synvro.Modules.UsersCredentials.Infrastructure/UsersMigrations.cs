using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Migrations of module 004 (schema <c>users</c>).</summary>
public static class UsersMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("users-credentials", typeof(UsersMigrations).Assembly, "Synvro.Modules.UsersCredentials.Infrastructure.Migrations.Sql");
}
