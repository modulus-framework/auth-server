using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The migrator does not go on while a database role of the application accepts the published password, <c>change-me</c> (gap G-31). When signing in cannot show whether it does, the
/// migrator stops too, unless the operator says they have checked (owner decision 2026-11-27, spec 000 section 9).
/// </summary>
public sealed partial class RolePasswordTests
{
    private readonly List<string> _warnings = [];

    private MigrationRunner Checking(string database, bool acceptUnchecked = false) =>
        new(database, [CoreMigrations.Source], new RolePasswords(AppPassword, RetentionPassword, acceptUnchecked), _warnings.Add);

    private async Task RunSqlAsync(string sql) => await ScalarAsync<int>(_server, sql + "; SELECT 1");

    /// <summary>Puts a line first in the server's access rules, so that it decides, and removes any put there before.</summary>
    private async Task AccessRuleAsync(string? rule)
    {
        var add = rule is null ? string.Empty : $" && sed -i \"1i {rule} # synvro-test\" \"$PGDATA/pg_hba.conf\"";
        Assert.True(await ScalarAsync<bool>(_server, $"CREATE TEMP TABLE done (x int); COPY done FROM PROGRAM 'sed -i \"/synvro-test/d\" \"$PGDATA/pg_hba.conf\"{add}'; SELECT pg_reload_conf()"));
        await Task.Delay(500); // the reload is a signal; it is not done when the call returns
    }

    private async Task<string> RefusesAsync(string database, bool acceptUnchecked, string[] named, string[] notNamed)
    {
        var refused = await Assert.ThrowsAsync<RolePasswordRequiredException>(() => Checking(database, acceptUnchecked).ApplyAsync(default));
        Assert.All(named, role => Assert.Contains(role, refused.Message, StringComparison.Ordinal));
        Assert.All(notNamed, role => Assert.DoesNotContain(role, refused.Message, StringComparison.Ordinal));
        Assert.DoesNotContain(AppPassword, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(RetentionPassword, refused.Message, StringComparison.Ordinal);
        return refused.Message;
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    public async Task A_role_that_accepts_the_published_password_stops_every_run()
    {
        await Runner(_server, AppPassword, RetentionPassword).ApplyAsync(default);
        var untouched = await NewDatabaseAsync("untouched");
        await RunSqlAsync("ALTER ROLE synvro_app PASSWORD 'change-me'");

        // With nothing left to apply, and on a database where everything is: no setting lets it through.
        await RefusesAsync(_server, acceptUnchecked: false, ["synvro_app"], ["synvro_retention"]);
        await RefusesAsync(_server, acceptUnchecked: true, ["synvro_app"], ["synvro_retention"]);
        await RefusesAsync(untouched, acceptUnchecked: true, ["synvro_app"], ["synvro_retention"]);
        Assert.True(await ScalarAsync<bool>(untouched, "SELECT to_regnamespace('core') IS NULL AND to_regnamespace('quartz') IS NULL"));

        await RunSqlAsync("ALTER ROLE synvro_retention PASSWORD 'change-me'");
        await RefusesAsync(_server, acceptUnchecked: false, ["synvro_app", "synvro_retention"], []);

        // A role that signs in but may not connect to this database has still had its password accepted.
        await RunSqlAsync($"ALTER ROLE synvro_app PASSWORD '{AppPassword}'; REVOKE CONNECT ON DATABASE synvro FROM PUBLIC");
        await RefusesAsync(_server, acceptUnchecked: true, ["synvro_retention"], ["synvro_app"]);

        // A role that cannot sign in at all uses no password.
        await RunSqlAsync("ALTER ROLE synvro_retention NOLOGIN");
        Assert.Empty(await Checking(_server).ApplyAsync(default));
        Assert.Empty(_warnings);
    }

    // The erasing role of FR-RLM-010 has no login until an operator gives it one, with a password; from then on it is held to the same rule.
    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("FR", "FR-RLM-010")]
    public async Task The_erasing_role_is_held_to_the_same_rule_once_an_operator_lets_it_sign_in()
    {
        await Runner(_server, AppPassword, RetentionPassword).ApplyAsync(default);
        await RunSqlAsync("CREATE ROLE synvro_eraser NOLOGIN");
        Assert.Empty(await Checking(_server).ApplyAsync(default));

        await RunSqlAsync("ALTER ROLE synvro_eraser LOGIN PASSWORD 'change-me'");

        await RefusesAsync(_server, acceptUnchecked: true, ["synvro_eraser"], ["synvro_app", "synvro_retention"]);
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [InlineData("host all synvro_app all reject")] // this machine may not sign in as the role
    [InlineData("host all synvro_app all trust")] // any password is accepted from here
    public async Task A_password_that_cannot_be_checked_stops_the_run_unless_the_operator_has_checked(string rule)
    {
        await Runner(_server, AppPassword, RetentionPassword).ApplyAsync(default);
        await AccessRuleAsync(rule);

        var message = await RefusesAsync(_server, acceptUnchecked: false, ["synvro_app", "Database:AcceptUncheckedRolePasswords"], ["synvro_retention"]);
        Assert.DoesNotContain(rule, message, StringComparison.Ordinal);
        Assert.Empty(_warnings);

        Assert.Empty(await Checking(_server, acceptUnchecked: true).ApplyAsync(default));
        var warning = Assert.Single(_warnings);
        Assert.Contains("synvro_app", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("synvro_retention", warning, StringComparison.Ordinal);

        // The setting covers only what cannot be checked: the other role is still held to its password.
        await RunSqlAsync("ALTER ROLE synvro_retention PASSWORD 'change-me'");
        await RefusesAsync(_server, acceptUnchecked: true, ["synvro_retention"], []);

        await AccessRuleAsync(null);
        await RunSqlAsync($"ALTER ROLE synvro_retention PASSWORD '{RetentionPassword}'");
        _warnings.Clear();
        Assert.Empty(await Checking(_server, acceptUnchecked: true).ApplyAsync(default));
        Assert.Empty(_warnings);
    }
}
