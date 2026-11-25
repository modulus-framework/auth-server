using Npgsql;

namespace Synvro.Spikes.S3;

[Trait("Spike", "S3")]
public class RlsTests(PgFixture pg) : IClassFixture<PgFixture>
{
    // E1: the organization is set per transaction, is visible inside it, and is gone after commit.
    [Fact]
    public async Task E1_setting_is_transaction_local()
    {
        await using var app = pg.AppSource("Maximum Pool Size=1");
        var organization = pg.Organizations[0];
        var inside = await OrganizationDb.InOrganizationAsync(app, organization, (c, t) => OrganizationDb.SettingAsync(c, t));
        Assert.Equal(organization.ToString(), inside);

        await using var conn = await app.OpenConnectionAsync();
        Assert.True(string.IsNullOrEmpty(await OrganizationDb.SettingAsync(conn, null))); // after commit: unset or empty, never the old organization
    }

    // E1(b)/plan risk: set_config(..., true) outside a transaction block is a no-op that does not persist (autocommit statement).
    [Fact]
    public async Task E1_set_outside_a_transaction_does_not_persist()
    {
        await using var app = pg.AppSource("Maximum Pool Size=1");
        await using (var conn = await app.OpenConnectionAsync())
        {
            await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @r, true)", conn);
            set.Parameters.AddWithValue("r", pg.Organizations[0].ToString());
            await set.ExecuteScalarAsync();
            Assert.True(string.IsNullOrEmpty(await OrganizationDb.SettingAsync(conn, null)));
            await using var read = new NpgsqlCommand("SELECT count(*) FROM items", conn);
            Assert.Equal(0L, await read.ExecuteScalarAsync()); // fail closed
        }
    }

    // E2: no context -> zero rows (both never-set and previously-set connection); writes without context fail; cross-organization writes fail.
    [Fact]
    public async Task E2_missing_context_fails_closed_for_reads_and_writes()
    {
        await using var app = pg.AppSource("Maximum Pool Size=1");
        Assert.NotEmpty(await OrganizationDb.InOrganizationAsync(app, pg.Organizations[0], OrganizationDb.ListItemsAsync));          // makes the setting "previously set" on this connection
        Assert.Empty(await OrganizationDb.InOrganizationAsync(app, null, OrganizationDb.ListItemsAsync));                     // empty-string case: no error, no rows

        var ex = await Assert.ThrowsAsync<PostgresException>(() => OrganizationDb.InOrganizationAsync(app, null, async (c, t) =>
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO items(id, organization_id, name) VALUES (@i, @r, 'x')", c, t);
            cmd.Parameters.AddWithValue("i", Guid.CreateVersion7());
            cmd.Parameters.AddWithValue("r", pg.Organizations[0]);
            return await cmd.ExecuteNonQueryAsync();
        }));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);

        // Context for organization A cannot write a row for organization B, nor move a row to B.
        await Assert.ThrowsAsync<PostgresException>(() => OrganizationDb.InOrganizationAsync(app, pg.Organizations[0], async (c, t) =>
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO items(id, organization_id, name) VALUES (@i, @r, 'y')", c, t);
            cmd.Parameters.AddWithValue("i", Guid.CreateVersion7());
            cmd.Parameters.AddWithValue("r", pg.Organizations[1]);
            return await cmd.ExecuteNonQueryAsync();
        }));
        await Assert.ThrowsAsync<PostgresException>(() => OrganizationDb.InOrganizationAsync(app, pg.Organizations[0], async (c, t) =>
        {
            await using var cmd = new NpgsqlCommand("UPDATE items SET organization_id=@r WHERE name LIKE @p", c, t);
            cmd.Parameters.AddWithValue("r", pg.Organizations[1]);
            cmd.Parameters.AddWithValue("p", pg.Organizations[0].ToString("N") + "-%");
            return await cmd.ExecuteNonQueryAsync();
        }));

        // Non-existent organization: zero rows.
        Assert.Empty(await OrganizationDb.InOrganizationAsync(app, Guid.NewGuid(), OrganizationDb.ListItemsAsync));
    }

    // E2 at scale: 10 000 randomised requests, 128 concurrent, pool of 8 to force reuse, mixed with bad requests. No row may belong to another organization.
    [Fact]
    public async Task E2_ten_thousand_concurrent_requests_never_see_another_organization()
    {
        await using var app = pg.AppSource("Maximum Pool Size=8;Timeout=60");
        var violations = 0;
        var noContextRows = 0;
        var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        using var gate = new SemaphoreSlim(128);

        var tasks = Enumerable.Range(0, 10_000).Select(async i =>
        {
            await gate.WaitAsync();
            try
            {
                var rnd = Random.Shared;
                var organization = pg.Organizations[rnd.Next(pg.Organizations.Length)];
                switch (rnd.Next(10))
                {
                    case 0: // no context
                        Interlocked.Add(ref noContextRows, (await OrganizationDb.InOrganizationAsync(app, null, OrganizationDb.ListItemsAsync)).Count);
                        break;
                    case 1: // exception before commit
                        try
                        {
                            await OrganizationDb.InOrganizationAsync<int>(app, organization, (_, _) => throw new InvalidOperationException("boom"));
                        }
                        catch (InvalidOperationException)
                        {
                            failures.AddOrUpdate("exception", 1, (_, n) => n + 1);
                        }

                        break;
                    case 2: // rollback
                        await OrganizationDb.InOrganizationAsync(app, organization, OrganizationDb.ListItemsAsync, commit: false);
                        break;
                    case 3: // cancellation mid-transaction
                        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(rnd.Next(1, 4))))
                        {
                            try
                            {
                                await OrganizationDb.InOrganizationAsync(app, organization, async (c, t) =>
                                {
                                    await using var cmd = new NpgsqlCommand("SELECT pg_sleep(0.05)", c, t);
                                    await cmd.ExecuteNonQueryAsync(cts.Token);
                                    return 0;
                                }, ct: cts.Token);
                            }
                            catch (Exception e) when (e is OperationCanceledException or NpgsqlException)
                            {
                                failures.AddOrUpdate("cancel", 1, (_, n) => n + 1);
                            }
                        }

                        break;
                    default:
                        var rows = await OrganizationDb.InOrganizationAsync(app, organization, OrganizationDb.ListItemsAsync);
                        if (rows.Count != PgFixture.ItemsPerOrganization || rows.Any(r => r.Organization != organization))
                        {
                            Interlocked.Increment(ref violations);
                        }

                        break;
                }
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);

        Assert.Equal(0, violations);
        Assert.Equal(0, noContextRows);
    }

    // E3: one physical connection reused across organizations and failure paths; a request never observes the previous organization.
    [Theory]
    [InlineData("Maximum Pool Size=1")]
    [InlineData("Maximum Pool Size=1;No Reset On Close=true")]
    public async Task E3_pool_reuse_does_not_leak_the_previous_organization(string options)
    {
        await using var app = pg.AppSource(options);
        var (a, b) = (pg.Organizations[0], pg.Organizations[1]);
        var pids = new HashSet<int>();

        async Task<List<(Guid Organization, string Name)>> Read(Guid? organization, bool commit = true)
        {
            return await OrganizationDb.InOrganizationAsync(app, organization, async (c, t) =>
            {
                pids.Add(await OrganizationDb.BackendPidAsync(c, t));
                return await OrganizationDb.ListItemsAsync(c, t);
            }, commit);
        }

        Assert.All(await Read(a), r => Assert.Equal(a, r.Organization));
        Assert.All(await Read(b), r => Assert.Equal(b, r.Organization));
        Assert.Empty(await Read(null));
        Assert.All(await Read(a, commit: false), r => Assert.Equal(a, r.Organization));
        Assert.Empty(await Read(null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => OrganizationDb.InOrganizationAsync<int>(app, a, (_, _) => throw new InvalidOperationException()));
        Assert.All(await Read(b), r => Assert.Equal(b, r.Organization));
        Assert.Empty(await Read(null));

        Assert.Single(pids); // the same backend served every request
    }

    // E5: the application role cannot bypass or alter the policy; the owner is still bound by FORCE; audit is append-only.
    [Fact]
    public async Task E5_app_role_cannot_bypass_rls_and_audit_is_append_only()
    {
        await using var app = pg.AppSource();
        async Task<PostgresException> Fails(string sql, Guid? organization = null) =>
            await Assert.ThrowsAsync<PostgresException>(() => OrganizationDb.InOrganizationAsync(app, organization, async (c, t) =>
            {
                await using var cmd = new NpgsqlCommand(sql, c, t);
                return await cmd.ExecuteNonQueryAsync();
            }));

        await Fails("ALTER TABLE items DISABLE ROW LEVEL SECURITY");
        await Fails("ALTER TABLE items NO FORCE ROW LEVEL SECURITY");
        await Fails("DROP POLICY organization_isolation ON items");
        await Fails("SET ROLE synvro_migrator");
        await Fails("CREATE TABLE t (id int)");
        await Fails("UPDATE audit SET event='x'", pg.Organizations[0]);
        await Fails("DELETE FROM audit", pg.Organizations[0]);
        Assert.False(await ScalarBool(app, "SELECT rolbypassrls OR rolsuper FROM pg_roles WHERE rolname = current_user"));

        // Owner without context: FORCE ROW LEVEL SECURITY means the policy applies to the table owner too.
        await using var owner = new NpgsqlConnection(pg.ConnectionFor("synvro_migrator", "Pooling=false"));
        await owner.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM items", owner);
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }

    private static Task<bool> ScalarBool(NpgsqlDataSource source, string sql) =>
        OrganizationDb.InOrganizationAsync(source, null, async (c, t) => (bool)(await new NpgsqlCommand(sql, c, t).ExecuteScalarAsync())!);
}

[Trait("Spike", "S3")]
public class ControlTests(PgFixture pg) : IClassFixture<PgFixture>
{
    // Negative control: a BYPASSRLS/superuser connection sees every organization, so the harness's cross-organization checks are able to fail.
    [Fact]
    public async Task Control_superuser_sees_all_rows_without_context()
    {
        await using var admin = new NpgsqlConnection(pg.ConnectionFor("postgres", "Pooling=false"));
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM items", admin);
        Assert.Equal((long)PgFixture.OrganizationCount * PgFixture.ItemsPerOrganization, await cmd.ExecuteScalarAsync());
    }
}
