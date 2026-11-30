using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Health;

namespace Synvro.BuildingBlocks.Infrastructure.Migrations;

/// <summary>
/// One forward-only SQL migration. Applied scripts are immutable: the checksum is verified on every run. The line ends of a script are those of the checkout that built the migrator, so
/// they are not part of it (gap G-35).
/// </summary>
public sealed record SqlMigration(string Id, string Sql)
{
    private string WithLf => Sql.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>What a run records: the hash of the script with LF line ends.</summary>
    public string Checksum => Hash(WithLf);

    /// <summary>
    /// Whether a recorded checksum is this script's. Earlier builds recorded the hash of the text as it was embedded, with LF or with CRLF line ends, so both are accepted and neither is
    /// rewritten.
    /// </summary>
    public bool Matches(string stored) => stored == Checksum || stored == Hash(WithLf.Replace("\n", "\r\n", StringComparison.Ordinal));

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>A module contributes its migrations through a source (embedded SQL files). Order is by id.</summary>
public interface IMigrationSource
{
    string Name { get; }

    IReadOnlyList<SqlMigration> GetMigrations();
}

/// <summary>Reads <c>*.sql</c> files embedded in an assembly under a resource folder, ordered by file name.</summary>
public sealed class EmbeddedMigrationSource(string name, Assembly assembly, string resourcePrefix) : IMigrationSource
{
    public string Name => name;

    public IReadOnlyList<SqlMigration> GetMigrations() =>
        assembly.GetManifestResourceNames()
            .Where(r => r.StartsWith(resourcePrefix, StringComparison.Ordinal) && r.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(r =>
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(r)!);
                return new SqlMigration($"{name}:{r[resourcePrefix.Length..].TrimStart('.')}", reader.ReadToEnd());
            })
            .ToList();
}

/// <summary>Migrations of module 000 (schemas, roles, outbox).</summary>
public static class CoreMigrations
{
    public static IMigrationSource Source { get; } =
        new EmbeddedMigrationSource("core", typeof(CoreMigrations).Assembly, "Synvro.BuildingBlocks.Infrastructure.Migrations.Sql");

    /// <summary>The migration that creates the login roles.</summary>
    internal const string RolesMigration = "core:0001_core_foundation.sql";
}

/// <summary>
/// A login role's password is not one the migrator goes on with: it would have been created without one of its own, an existing role accepts the published one, or that could not be
/// checked. The message names roles and settings and never a value.
/// </summary>
public sealed class RolePasswordRequiredException(string message) : InvalidOperationException(message);

/// <summary>
/// Role passwords for the application roles; set as session settings so they never appear in a script. <paramref name="AcceptUnchecked"/> is the operator's statement that they have
/// checked the passwords the migrator cannot check by signing in; it never covers a role seen to accept the published one.
/// </summary>
public sealed record RolePasswords(string? App, string? Retention, bool AcceptUnchecked = false);

/// <summary>Applies pending migrations under an advisory lock, each in its own transaction (forward-only, expand/contract).</summary>
public sealed class MigrationRunner(string connectionString, IEnumerable<IMigrationSource> sources, RolePasswords? passwords = null, Action<string>? warn = null)
{
    private const long LockKey = 7_212_000_001;

    private const string PublishedPassword = "change-me";

    public async Task<IReadOnlyList<string>> ApplyAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await Exec(connection, $"SELECT pg_advisory_lock({LockKey})", cancellationToken);
        try
        {
            // Before anything is changed.
            await RequireRolePasswordsAsync(connection, cancellationToken);
            await RefusePublishedPasswordsAsync(connection, cancellationToken);
            await Exec(connection, "CREATE SCHEMA IF NOT EXISTS core", cancellationToken);
            await Exec(connection, "CREATE TABLE IF NOT EXISTS core.schema_migrations (id text PRIMARY KEY, checksum text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now())", cancellationToken);
            var applied = await LoadAppliedAsync(connection, cancellationToken);
            var done = new List<string>();
            foreach (var migration in sources.SelectMany(s => s.GetMigrations()))
            {
                if (applied.TryGetValue(migration.Id, out var checksum))
                {
                    if (!migration.Matches(checksum))
                    {
                        throw new InvalidOperationException($"Migration {migration.Id} was changed after it was applied. Applied migrations are immutable; add a new migration instead.");
                    }

                    continue;
                }

                await using var tx = await connection.BeginTransactionAsync(cancellationToken);
                await SetSettingAsync(connection, tx, "synvro.app_password", passwords?.App, cancellationToken);
                await SetSettingAsync(connection, tx, "synvro.retention_password", passwords?.Retention, cancellationToken);
                await using (var command = new NpgsqlCommand(migration.Sql, connection, tx))
                {
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var record = new NpgsqlCommand("INSERT INTO core.schema_migrations (id, checksum) VALUES (@id, @checksum)", connection, tx))
                {
                    record.Parameters.AddWithValue("id", migration.Id);
                    record.Parameters.AddWithValue("checksum", migration.Checksum);
                    await record.ExecuteNonQueryAsync(cancellationToken);
                }

                await tx.CommitAsync(cancellationToken);
                done.Add(migration.Id);
            }

            return done;
        }
        finally
        {
            await Exec(connection, $"SELECT pg_advisory_unlock({LockKey})", CancellationToken.None);
        }
    }

    /// <summary>
    /// The migration that creates the login roles gives a role without a password the published one, <c>change-me</c> (it is applied, so it cannot be edited: gap G-31). So while it is
    /// still to run, every role it would create needs a password of its own. A role that exists is left as it is, here: <see cref="RefusePublishedPasswordsAsync"/> looks at it.
    /// </summary>
    private async Task RequireRolePasswordsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (!sources.SelectMany(s => s.GetMigrations()).Any(m => m.Id == CoreMigrations.RolesMigration))
        {
            return;
        }

        await using (var history = new NpgsqlCommand("SELECT to_regclass('core.schema_migrations') IS NOT NULL", connection))
        {
            if ((bool)(await history.ExecuteScalarAsync(cancellationToken))! && (await LoadAppliedAsync(connection, cancellationToken)).ContainsKey(CoreMigrations.RolesMigration))
            {
                return;
            }
        }

        var unusable = new List<string>();
        foreach (var (role, password, setting) in new[] { ("synvro_app", passwords?.App, "Database:AppPassword"), ("synvro_retention", passwords?.Retention, "Database:RetentionPassword") })
        {
            if (!string.IsNullOrWhiteSpace(password) && !password.Trim().Equals(PublishedPassword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await using var exists = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @role)", connection);
            exists.Parameters.AddWithValue("role", role);
            if (!(bool)(await exists.ExecuteScalarAsync(cancellationToken))!)
            {
                unusable.Add($"'{setting}' (for the role {role})");
            }
        }

        if (unusable.Count > 0)
        {
            throw new RolePasswordRequiredException($"Nothing was changed. A database role would be created without a password of its own: set {string.Join(" and ", unusable)}, not empty and not the published placeholder.");
        }
    }

    private enum SignIn
    {
        PasswordRefused,
        PasswordAccepted,
        Unanswered,
    }

    /// <summary>
    /// No run goes on while a role of the application accepts the published password (gap G-31). What a role accepts is only shown by signing in as it, so each one that may sign in is
    /// tried from here. That says nothing about the access rules the server applies to other machines, and each run leaves a failed sign-in per role in the server's log.
    /// </summary>
    private async Task RefusePublishedPasswordsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (!sources.SelectMany(s => s.GetMigrations()).Any(m => m.Id == CoreMigrations.RolesMigration))
        {
            return;
        }

        var roles = new List<string>();
        await using (var command = new NpgsqlCommand("SELECT rolname FROM pg_roles WHERE rolname IN ('synvro_app', 'synvro_retention', 'synvro_eraser') AND rolcanlogin ORDER BY rolname", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                roles.Add(reader.GetString(0));
            }
        }

        var published = new List<string>();
        var unanswered = new List<string>();
        foreach (var role in roles)
        {
            var (answer, state) = await TrySignInAsync(role, PublishedPassword, cancellationToken);
            if (answer == SignIn.Unanswered)
            {
                unanswered.Add($"{role} (signing in from here is refused before the password is judged: {state})");
            }
            else if (answer == SignIn.PasswordAccepted)
            {
                // A server that asks for no password accepts this one too, and then shows nothing about the role's own.
                if ((await TrySignInAsync(role, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)), cancellationToken)).Answer == SignIn.PasswordAccepted)
                {
                    unanswered.Add($"{role} (the server accepts any password for it from here)");
                }
                else
                {
                    published.Add(role);
                }
            }
        }

        if (published.Count > 0)
        {
            throw new RolePasswordRequiredException($"Nothing was changed. These database roles accept the published placeholder password: {string.Join(" and ", published)}. Give each its own with ALTER ROLE ... PASSWORD, update the connection strings that use it, and run the migrator again.");
        }

        if (unanswered.Count == 0)
        {
            return;
        }

        var which = string.Join("; ", unanswered);
        if (passwords?.AcceptUnchecked != true)
        {
            throw new RolePasswordRequiredException($"Nothing was changed. It could not be checked that these database roles refuse the published placeholder password: {which}. Let the migrator sign in as each with password authentication, or, after checking the passwords yourself, set 'Database:AcceptUncheckedRolePasswords' to true.");
        }

        warn?.Invoke($"WARNING: not checked that these database roles refuse the published placeholder password, accepted by 'Database:AcceptUncheckedRolePasswords': {which}.");
    }

    private async Task<(SignIn Answer, string? State)> TrySignInAsync(string role, string password, CancellationToken cancellationToken)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString) { Username = role, Password = password, Pooling = false };
        try
        {
            await using var attempt = new NpgsqlConnection(target.ConnectionString);
            await attempt.OpenAsync(cancellationToken);
            return (SignIn.PasswordAccepted, null);
        }
        catch (PostgresException ex)
        {
            return ex.SqlState switch
            {
                PostgresErrorCodes.InvalidPassword => (SignIn.PasswordRefused, null),
                // The server asks for the password before it asks whether the role may use this database.
                PostgresErrorCodes.InsufficientPrivilege => (SignIn.PasswordAccepted, null),
                _ => (SignIn.Unanswered, "SQLSTATE " + ex.SqlState),
            };
        }
        catch (Exception ex) when (ex is NpgsqlException or System.Net.Sockets.SocketException or IOException or TimeoutException)
        {
            return (SignIn.Unanswered, ex.GetType().Name);
        }
    }

    private static async Task SetSettingAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string name, string? value, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT set_config(@name, @value, true)", connection, tx);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("value", value ?? string.Empty);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<Dictionary<string, string>> LoadAppliedAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var command = new NpgsqlCommand("SELECT id, checksum FROM core.schema_migrations", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    private static async Task Exec(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Readiness probe: pending migrations are the known ones not yet recorded in <c>core.schema_migrations</c>.</summary>
public sealed class PendingMigrationsProbe(string connectionString, IEnumerable<IMigrationSource> sources) : IPendingMigrationsProbe
{
    public async Task<IReadOnlyList<string>> GetPendingAsync(CancellationToken cancellationToken)
    {
        var known = sources.SelectMany(s => s.GetMigrations()).Select(m => m.Id).ToList();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var exists = new NpgsqlCommand("SELECT to_regclass('core.schema_migrations') IS NOT NULL", connection);
        if (!(bool)(await exists.ExecuteScalarAsync(cancellationToken))!)
        {
            return known;
        }

        await using var command = new NpgsqlCommand("SELECT id FROM core.schema_migrations", connection);
        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            applied.Add(reader.GetString(0));
        }

        return known.Where(id => !applied.Contains(id)).ToList();
    }
}
