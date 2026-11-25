using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Host.Web.Tests;

public class MigrationTests
{
    // --- FR-FND-008 / data model of module 000: the core migration set is discoverable, ordered, immutable and secret-free.
    [Fact]
    [Trait("FR", "FR-FND-008")]
    [Trait("AS", "AS-FND-10")]
    public void Core_migrations_are_embedded_ordered_and_start_with_the_foundation_script()
    {
        var migrations = CoreMigrations.Source.GetMigrations();

        Assert.NotEmpty(migrations);
        Assert.Equal("core:0001_core_foundation.sql", migrations[0].Id);
        Assert.Equal(migrations.Select(m => m.Id).Order(StringComparer.Ordinal).ToList(), migrations.Select(m => m.Id).ToList());
    }

    [Fact]
    [Trait("FR", "FR-FND-008")]
    [Trait("AS", "AS-FND-10")]
    public void The_foundation_migration_creates_the_core_tables_and_never_contains_a_password()
    {
        var sql = CoreMigrations.Source.GetMigrations()[0].Sql;

        Assert.Contains("core.outbox_messages", sql, StringComparison.Ordinal);
        Assert.Contains("core.consumed_events", sql, StringComparison.Ordinal);
        Assert.Contains("FORCE ROW LEVEL SECURITY", sql, StringComparison.Ordinal);
        Assert.Contains("NOBYPASSRLS", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("PASSWORD '", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("FR", "FR-FND-008")]
    [Trait("AS", "AS-FND-10")]
    public void A_migrations_checksum_changes_when_its_script_changes()
    {
        var original = new SqlMigration("x:1", "SELECT 1");

        Assert.Equal(original.Checksum, new SqlMigration("x:1", "SELECT 1").Checksum);
        Assert.NotEqual(original.Checksum, new SqlMigration("x:1", "SELECT 2").Checksum);
    }
}
