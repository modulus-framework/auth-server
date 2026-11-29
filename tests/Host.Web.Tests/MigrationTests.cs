using System.Security.Cryptography;
using System.Text;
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

    // --- FR-FND-008 / AS-FND-14: the line ends of the machine that built the migrator are not a change (gap G-35).
    [Theory]
    [InlineData("SELECT 1;\nSELECT 2;\n", "SELECT 1;\r\nSELECT 2;\r\n")]
    [InlineData("SELECT 1;\r\nSELECT 2;\r\n", "SELECT 1;\nSELECT 2;\n")]
    [Trait("FR", "FR-FND-008")]
    [Trait("AS", "AS-FND-14")]
    public void A_script_that_differs_only_in_line_ends_has_the_same_checksum_and_accepts_both_stored_forms(string built, string other)
    {
        var migration = new SqlMigration("x:1", built);

        Assert.Equal(migration.Checksum, new SqlMigration("x:1", other).Checksum);
        // What earlier builds stored: the hash of the text exactly as it was embedded, with either kind of line end.
        Assert.True(migration.Matches(Hash(built)));
        Assert.True(migration.Matches(Hash(other)));
    }

    [Fact]
    [Trait("FR", "FR-FND-008")]
    [Trait("AS", "AS-FND-14")]
    public void A_changed_script_matches_no_stored_form_of_the_old_one()
    {
        var changed = new SqlMigration("x:1", "SELECT 1;\nSELECT 3;\n");

        Assert.False(changed.Matches(Hash("SELECT 1;\nSELECT 2;\n")));
        Assert.False(changed.Matches(Hash("SELECT 1;\r\nSELECT 2;\r\n")));
        // A lone carriage return is not a line end here: it stays part of the script.
        Assert.False(new SqlMigration("x:1", "SELECT 'a\rb'").Matches(Hash("SELECT 'a\nb'")));
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
