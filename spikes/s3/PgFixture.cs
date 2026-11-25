using Npgsql;

namespace Synvro.Spikes.S3;

/// <summary>Throwaway database per test class: roles from S3-plan 2.5, one organization-owned table with the policy shape from S3-plan 2.4.</summary>
public sealed class PgFixture : IAsyncLifetime
{
    private const string AdminDefault = "Host=127.0.0.1;Port=55432;Username=postgres;Password=spike;Database=postgres;Pooling=false";

    public const int OrganizationCount = 100;
    public const int ItemsPerOrganization = 20;

    public string DbName { get; } = "s3_" + Guid.NewGuid().ToString("N")[..12];

    public Guid[] Organizations { get; } = Enumerable.Range(0, OrganizationCount).Select(_ => Guid.CreateVersion7()).ToArray();

    private static string Admin => Environment.GetEnvironmentVariable("S3_ADMIN_CONN") ?? AdminDefault;

    public string ConnectionFor(string user, string extra = "") =>
        $"Host=127.0.0.1;Port=55432;Username={user};Password=spike;Database={DbName};{extra}";

    public NpgsqlDataSource AppSource(string extra = "") => NpgsqlDataSource.Create(ConnectionFor("synvro_app", extra));

    public async Task InitializeAsync()
    {
        await using (var admin = new NpgsqlConnection(Admin))
        {
            await admin.OpenAsync();
            await Exec(admin, "SELECT pg_advisory_lock(8675309)"); // roles are cluster-wide; fixtures start in parallel
            await Exec(admin, """
                DO $$ BEGIN
                  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname='synvro_migrator') THEN CREATE ROLE synvro_migrator LOGIN PASSWORD 'spike' NOSUPERUSER NOBYPASSRLS CREATEDB; END IF;
                  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname='synvro_platform') THEN CREATE ROLE synvro_platform NOLOGIN NOSUPERUSER NOBYPASSRLS; END IF;
                  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname='synvro_app') THEN CREATE ROLE synvro_app LOGIN PASSWORD 'spike' NOSUPERUSER NOBYPASSRLS; END IF;
                END $$;
                """);
            await Exec(admin, "GRANT synvro_platform TO synvro_app WITH INHERIT FALSE, SET TRUE");
            await Exec(admin, $"CREATE DATABASE {DbName} OWNER synvro_migrator");
            await Exec(admin, "SELECT pg_advisory_unlock(8675309)");
        }

        await using var owner = new NpgsqlConnection(ConnectionFor("synvro_migrator", "Pooling=false"));
        await owner.OpenAsync();
        await Exec(owner, """
            REVOKE ALL ON SCHEMA public FROM PUBLIC;
            GRANT USAGE ON SCHEMA public TO synvro_app, synvro_platform;
            CREATE TABLE items (id uuid PRIMARY KEY, organization_id uuid NOT NULL, name text NOT NULL, UNIQUE (organization_id, name));
            CREATE TABLE audit (id uuid PRIMARY KEY, organization_id uuid NOT NULL, event text NOT NULL);
            ALTER TABLE items ENABLE ROW LEVEL SECURITY; ALTER TABLE items FORCE ROW LEVEL SECURITY;
            ALTER TABLE audit ENABLE ROW LEVEL SECURITY; ALTER TABLE audit FORCE ROW LEVEL SECURITY;
            CREATE POLICY organization_isolation ON items
              USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
              WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
            CREATE POLICY organization_isolation ON audit
              USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
              WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
            GRANT SELECT, INSERT, UPDATE, DELETE ON items TO synvro_app;
            GRANT SELECT, INSERT ON audit TO synvro_app;
            -- PlatformScope (E7): explicit, per-table policies for the allow-listed cross-organization job; no BYPASSRLS, read-only here.
            GRANT SELECT ON items TO synvro_platform;
            CREATE POLICY platform_read ON items FOR SELECT TO synvro_platform USING (true);
            """);

        await using var app = AppSource();
        foreach (var organization in Organizations)
        {
            await OrganizationDb.InOrganizationAsync(app, organization, async (c, t) =>
            {
                for (var i = 0; i < ItemsPerOrganization; i++)
                {
                    await using var cmd = new NpgsqlCommand("INSERT INTO items(id, organization_id, name) VALUES (@id, @r, @n)", c, t);
                    cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
                    cmd.Parameters.AddWithValue("r", organization);
                    cmd.Parameters.AddWithValue("n", $"{organization:N}-{i}");
                    await cmd.ExecuteNonQueryAsync();
                }

                return 0;
            });
        }
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await Exec(admin, $"DROP DATABASE IF EXISTS {DbName} WITH (FORCE)");
    }

    private static async Task Exec(NpgsqlConnection c, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }
}

/// <summary>Reference shape of IOrganizationQuery / the unit-of-work hook: every access runs in a transaction that sets the organization transaction-locally.</summary>
public static class OrganizationDb
{
    public static async Task<T> InOrganizationAsync<T>(NpgsqlDataSource source, Guid? organization, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, bool commit = true, CancellationToken ct = default)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (organization is { } r)
        {
            await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @r, true)", conn, tx);
            set.Parameters.AddWithValue("r", r.ToString());
            await set.ExecuteScalarAsync(ct);
        }

        var result = await work(conn, tx);
        if (commit)
        {
            await tx.CommitAsync(ct);
        }
        else
        {
            await tx.RollbackAsync(ct);
        }

        return result;
    }

    public static async Task<List<(Guid Organization, string Name)>> ListItemsAsync(NpgsqlConnection c, NpgsqlTransaction t)
    {
        var rows = new List<(Guid, string)>();
        await using var cmd = new NpgsqlCommand("SELECT organization_id, name FROM items", c, t);
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
        {
            rows.Add((rd.GetGuid(0), rd.GetString(1)));
        }

        return rows;
    }

    public static readonly Guid PlatformOrganization = Guid.Empty;

    /// <summary>Reference shape of PlatformScope: audit first (same transaction, platform organization), then SET LOCAL ROLE for the rest of the transaction.</summary>
    public static Task<T> InPlatformScopeAsync<T>(NpgsqlDataSource source, string reason, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, bool commit = true) =>
        InOrganizationAsync(source, PlatformOrganization, async (c, t) =>
        {
            await using (var audit = new NpgsqlCommand("INSERT INTO audit(id, organization_id, event) VALUES (@i, @r, @e)", c, t))
            {
                audit.Parameters.AddWithValue("i", Guid.CreateVersion7());
                audit.Parameters.AddWithValue("r", PlatformOrganization);
                audit.Parameters.AddWithValue("e", "platform_scope_entered:" + reason);
                await audit.ExecuteNonQueryAsync();
            }

            await using (var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", c, t))
            {
                await role.ExecuteNonQueryAsync();
            }

            return await work(c, t);
        }, commit);

    public static async Task<string?> SettingAsync(NpgsqlConnection c, NpgsqlTransaction? t)
    {
        await using var cmd = new NpgsqlCommand("SELECT current_setting('app.organization_id', true)", c, t);
        return await cmd.ExecuteScalarAsync() as string;
    }

    public static async Task<int> BackendPidAsync(NpgsqlConnection c, NpgsqlTransaction t)
    {
        await using var cmd = new NpgsqlCommand("SELECT pg_backend_pid()", c, t);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }
}
