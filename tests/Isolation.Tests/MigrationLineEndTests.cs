using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Isolation.Tests;

/// <summary>A database migrated by a build with one kind of line end is upgraded by a build with the other (FR-FND-008, gap G-35).</summary>
[Trait("Category", "Isolation")]
public sealed class MigrationLineEndTests : IAsyncLifetime
{
    private const string Lf = "CREATE TABLE public.line_ends (id int);\nINSERT INTO public.line_ends VALUES (1);\n";

    private static readonly string Crlf = Lf.Replace("\n", "\r\n", StringComparison.Ordinal);

    private string _server = null!;
    private Func<Task> _remove = null!;

    public async Task InitializeAsync() => (_server, _remove) = await PostgresFixture.StartPostgresAsync();

    public async Task DisposeAsync() => await _remove();

    private sealed class Source(params SqlMigration[] migrations) : IMigrationSource
    {
        public string Name => "lines";

        public IReadOnlyList<SqlMigration> GetMigrations() => migrations;
    }

    private Task<IReadOnlyList<string>> ApplyAsync(string sql) => new MigrationRunner(_server, [new Source(new SqlMigration("lines:0001.sql", sql))]).ApplyAsync(default);

    private async Task<string> StoredAsync()
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT checksum FROM core.schema_migrations WHERE id = 'lines:0001.sql'", connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private async Task StoreAsync(string checksum)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("UPDATE core.schema_migrations SET checksum = @checksum WHERE id = 'lines:0001.sql'", connection);
        command.Parameters.AddWithValue("checksum", checksum);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait("FR", "FR-FND-008")]
    [Trait("AS", "AS-FND-14")]
    public async Task A_stored_checksum_of_either_kind_of_line_end_is_accepted_and_a_changed_script_is_not()
    {
        Assert.Single(await ApplyAsync(Crlf));
        Assert.Empty(await ApplyAsync(Lf));
        Assert.Empty(await ApplyAsync(Crlf));

        // As an earlier build with CRLF line ends stored it. It is accepted and left as it is.
        var earlier = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Crlf)));
        await StoreAsync(earlier);
        Assert.Empty(await ApplyAsync(Lf));
        Assert.Equal(earlier, await StoredAsync());

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync(Lf.Replace("(1)", "(2)", StringComparison.Ordinal)));
        Assert.Contains("lines:0001.sql", refused.Message, StringComparison.Ordinal);
    }
}
