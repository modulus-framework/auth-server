using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The migrator never creates a database role that can sign in with the password this repository publishes (FR-FND-005, gap G-31). Roles belong to the whole server, so this test has a
/// server of its own, and its steps share it in order.
/// </summary>
[Trait("Category", "Isolation")]
public sealed partial class RolePasswordTests : IAsyncLifetime
{
    private const string AppPassword = "own-app-pw-1";
    private const string RetentionPassword = "own-retention-pw-1";

    private string _server = null!;
    private Func<Task> _remove = null!;

    public async Task InitializeAsync() => (_server, _remove) = await PostgresFixture.StartPostgresAsync();

    public async Task DisposeAsync() => await _remove();

    private static MigrationRunner Runner(string database, string? app, string? retention) => new(database, [CoreMigrations.Source], new RolePasswords(app, retention));

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private async Task<string> NewDatabaseAsync(string name)
    {
        await ScalarAsync<int>(_server, $"CREATE DATABASE {name}; SELECT 1");
        return new NpgsqlConnectionStringBuilder(_server) { Database = name, Pooling = false }.ConnectionString;
    }

    private Task<string> SignInAsync(string role, string password) =>
        ScalarAsync<string>(new NpgsqlConnectionStringBuilder(_server) { Username = role, Password = password }.ConnectionString, "SELECT current_user::text");

    private async Task RefusedAsync(string? app, string? retention, params string[] named)
    {
        var refused = await Assert.ThrowsAsync<RolePasswordRequiredException>(() => Runner(_server, app, retention).ApplyAsync(default));

        foreach (var setting in new[] { "Database:AppPassword", "Database:RetentionPassword" })
        {
            Assert.Equal(named.Contains(setting), refused.Message.Contains(setting, StringComparison.Ordinal));
        }

        Assert.DoesNotContain(AppPassword, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(RetentionPassword, refused.Message, StringComparison.Ordinal);
        // Nothing was changed.
        Assert.True(await ScalarAsync<bool>(_server, "SELECT to_regnamespace('core') IS NULL AND to_regnamespace('quartz') IS NULL"));
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    public async Task A_role_is_never_created_without_a_password_of_its_own()
    {
        const string App = "Database:AppPassword";
        const string Retention = "Database:RetentionPassword";
        const string Roles = "SELECT count(*) FROM pg_roles WHERE rolname IN ('synvro_app', 'synvro_retention')";

        await RefusedAsync(null, null, App, Retention);
        await RefusedAsync(AppPassword, null, Retention);
        await RefusedAsync(null, RetentionPassword, App);
        await RefusedAsync(string.Empty, RetentionPassword, App);
        await RefusedAsync(AppPassword, "   ", Retention);
        await RefusedAsync(AppPassword, "change-me", Retention);
        await RefusedAsync(" Change-Me ", RetentionPassword, App);
        await Assert.ThrowsAsync<RolePasswordRequiredException>(() => new MigrationRunner(_server, [CoreMigrations.Source]).ApplyAsync(default));
        Assert.Equal(0, await ScalarAsync<long>(_server, Roles));

        // A role the operator made beforehand needs no password here; the other one still does.
        await ScalarAsync<int>(_server, "CREATE ROLE synvro_app LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD 'made-by-the-operator'; SELECT 1");
        await RefusedAsync(null, null, Retention);

        Assert.NotEmpty(await Runner(_server, null, RetentionPassword).ApplyAsync(default));

        Assert.Equal("synvro_app", await SignInAsync("synvro_app", "made-by-the-operator"));
        Assert.Equal("synvro_retention", await SignInAsync("synvro_retention", RetentionPassword));
        var wrong = await Assert.ThrowsAsync<PostgresException>(() => SignInAsync("synvro_retention", "change-me"));
        Assert.Equal(PostgresErrorCodes.InvalidPassword, wrong.SqlState);

        // Once the roles exist, no later run needs the passwords: not on the same database, and not on another one of this server.
        Assert.Empty(await Runner(_server, null, null).ApplyAsync(default));
        Assert.NotEmpty(await Runner(await NewDatabaseAsync("second"), null, null).ApplyAsync(default));
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    public async Task On_a_new_server_the_given_passwords_are_the_roles_passwords()
    {
        await Runner(_server, AppPassword, RetentionPassword).ApplyAsync(default);

        Assert.Equal("synvro_app", await SignInAsync("synvro_app", AppPassword));
        Assert.Equal("synvro_retention", await SignInAsync("synvro_retention", RetentionPassword));
    }
}
