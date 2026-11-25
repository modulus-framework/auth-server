using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Health;

namespace Synvro.BuildingBlocks.Infrastructure.Migrations;

/// <summary>One forward-only SQL migration. Applied scripts are immutable: the checksum is verified on every run.</summary>
public sealed record SqlMigration(string Id, string Sql)
{
    public string Checksum => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Sql)));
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
}

/// <summary>Role passwords for the application roles; set as session settings so they never appear in a script.</summary>
public sealed record RolePasswords(string? App, string? Retention);

/// <summary>Applies pending migrations under an advisory lock, each in its own transaction (forward-only, expand/contract).</summary>
public sealed class MigrationRunner(string connectionString, IEnumerable<IMigrationSource> sources, RolePasswords? passwords = null)
{
    private const long LockKey = 7_212_000_001;

    public async Task<IReadOnlyList<string>> ApplyAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await Exec(connection, $"SELECT pg_advisory_lock({LockKey})", cancellationToken);
        try
        {
            await Exec(connection, "CREATE SCHEMA IF NOT EXISTS core", cancellationToken);
            await Exec(connection, "CREATE TABLE IF NOT EXISTS core.schema_migrations (id text PRIMARY KEY, checksum text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now())", cancellationToken);
            var applied = await LoadAppliedAsync(connection, cancellationToken);
            var done = new List<string>();
            foreach (var migration in sources.SelectMany(s => s.GetMigrations()))
            {
                if (applied.TryGetValue(migration.Id, out var checksum))
                {
                    if (checksum != migration.Checksum)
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
