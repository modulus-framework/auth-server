using System.Diagnostics;
using Dapper;
using Npgsql;

namespace Synvro.Spikes.S3;

/// <summary>E6: performance at 1 M users, skewed distribution (one organization with 500 k, 99 organizations with ~5 k). Runs only with S3_PERF=1 (it seeds 1 M rows).</summary>
[Trait("Spike", "S3-perf")]
public class PerfTests : IAsyncLifetime
{
    private readonly string _db = "s3perf_" + Guid.NewGuid().ToString("N")[..10];
    private static string Admin => Environment.GetEnvironmentVariable("S3_ADMIN_CONN") ?? "Host=127.0.0.1;Port=55432;Username=postgres;Password=spike;Database=postgres;Pooling=false";

    private string Conn(string user) => $"Host=127.0.0.1;Port=55432;Username={user};Password=spike;Database={_db};Maximum Pool Size=40;Timeout=60";

    private static bool Enabled => Environment.GetEnvironmentVariable("S3_PERF") == "1";

    private Guid _big;
    private Guid _small;

    public async Task InitializeAsync()
    {
        if (!Enabled)
        {
            return;
        }

        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await admin.ExecuteAsync("SELECT pg_advisory_lock(8675309)");
        await admin.ExecuteAsync("""
            DO $$ BEGIN
              IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname='synvro_app') THEN CREATE ROLE synvro_app LOGIN PASSWORD 'spike' NOSUPERUSER NOBYPASSRLS; END IF;
            END $$;
            """);
        await admin.ExecuteAsync("SELECT pg_advisory_unlock(8675309)");
        await admin.ExecuteAsync($"CREATE DATABASE {_db}");
        await using var c = new NpgsqlConnection(Conn("postgres"));
        await c.OpenAsync();
        _big = Guid.CreateVersion7();
        _small = Guid.CreateVersion7();
        await c.ExecuteAsync("""
            CREATE TABLE organizations_seed (n int, organization_id uuid);
            CREATE TABLE users_rls (id uuid NOT NULL, organization_id uuid NOT NULL, username text NOT NULL, email_normalized text NOT NULL);
            """);
        var organizations = new List<Guid> { _big, _small };
        organizations.AddRange(Enumerable.Range(0, 98).Select(_ => Guid.CreateVersion7()));
        foreach (var (r, i) in organizations.Select((r, i) => (r, i)))
        {
            var count = i == 0 ? 500_000 : 5_050;
            await c.ExecuteAsync("INSERT INTO users_rls SELECT gen_random_uuid(), @r, 'user' || g, 'user' || g || '@example.test' FROM generate_series(1, @n) g", new { r, n = count });
        }

        await c.ExecuteAsync("""
            CREATE TABLE users_plain AS SELECT * FROM users_rls;
            ALTER TABLE users_rls ADD PRIMARY KEY (organization_id, id);
            CREATE UNIQUE INDEX ON users_rls (organization_id, username);
            CREATE UNIQUE INDEX ON users_rls (organization_id, email_normalized);
            CREATE INDEX ON users_rls (organization_id, username text_pattern_ops);
            ALTER TABLE users_plain ADD PRIMARY KEY (organization_id, id);
            CREATE UNIQUE INDEX ON users_plain (organization_id, username);
            CREATE UNIQUE INDEX ON users_plain (organization_id, email_normalized);
            CREATE INDEX ON users_plain (organization_id, username text_pattern_ops);
            ALTER TABLE users_rls ENABLE ROW LEVEL SECURITY; ALTER TABLE users_rls FORCE ROW LEVEL SECURITY;
            CREATE POLICY organization_isolation ON users_rls
              USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
              WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
            GRANT USAGE ON SCHEMA public TO synvro_app;
            GRANT SELECT ON users_rls, users_plain TO synvro_app;
            ANALYZE;
            """);
    }

    public async Task DisposeAsync()
    {
        if (!Enabled)
        {
            return;
        }

        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {_db} WITH (FORCE)");
    }

    private static readonly (string Name, string Sql)[] Queries =
    [
        ("list page of 50", "SELECT id, username FROM {T} WHERE {F} id > @after ORDER BY id LIMIT 50"),
        ("lookup username", "SELECT id FROM {T} WHERE {F} username = 'user4242'"),
        ("lookup email", "SELECT id FROM {T} WHERE {F} email_normalized = 'user4243@example.test'"),
        ("prefix search", "SELECT id FROM {T} WHERE {F} username LIKE 'user42%' ORDER BY username LIMIT 50"),
        ("count", "SELECT count(*) FROM {T} WHERE {F} true"),
    ];

    [SkippableOrSilent]
    public async Task E6_one_million_users_latency_by_variant()
    {
        if (!Enabled)
        {
            return;
        }

        await using var app = NpgsqlDataSource.Create(Conn("synvro_app"));
        var report = new System.Text.StringBuilder();
        foreach (var (label, organization) in new[] { ("big organization (500k)", _big), ("small organization (5k)", _small) })
        {
            foreach (var (variant, table, useFilter, useRls) in new[] { ("(ii) filter only (baseline: plain table, explicit organization predicate)", "users_plain", true, false), ("(iii) RLS only", "users_rls", false, true), ("(iv) RLS + filter", "users_rls", true, true) })
            {
                foreach (var (name, template) in Queries)
                {
                    var sql = template.Replace("{T}", table, StringComparison.Ordinal).Replace("{F}", useFilter ? "organization_id = @organization AND" : string.Empty, StringComparison.Ordinal);
                    var latencies = new System.Collections.Concurrent.ConcurrentBag<double>();
                    using var gate = new SemaphoreSlim(20);
                    await Task.WhenAll(Enumerable.Range(0, 1000).Select(async iteration =>
                    {
                        await gate.WaitAsync();
                        try
                        {
                            var sw = Stopwatch.StartNew();
                            await using var conn = await app.OpenConnectionAsync();
                            await using var tx = await conn.BeginTransactionAsync();
                            if (useRls)
                            {
                                await conn.ExecuteAsync("SELECT set_config('app.organization_id', @r, true)", new { r = organization.ToString() }, tx);
                            }

                            _ = await conn.QueryAsync(sql, new { organization, after = Guid.Empty }, tx);
                            await tx.CommitAsync();
                            latencies.Add(sw.Elapsed.TotalMilliseconds);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }));
                    var sorted = latencies.Order().ToArray();
                    double P(double q) => sorted[(int)(q * (sorted.Length - 1))];
                    report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"S3-E6 | {label} | {variant} | {name} | p50 {P(0.5):F1} ms | p95 {P(0.95):F1} ms | p99 {P(0.99):F1} ms");
                }
            }
        }

        Console.WriteLine(report.ToString());
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "e6-results.txt"), report.ToString());
    }
}

/// <summary>Fact that is a plain pass when S3_PERF is not set, so the normal run stays fast.</summary>
public sealed class SkippableOrSilentAttribute : FactAttribute
{
}
