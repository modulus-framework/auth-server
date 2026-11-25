using Npgsql;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Spike S3 results turned into the reusable isolation suite (ADR-002): organization context fails closed, rows of another organization are never visible or writable,
/// and platform-scope tables are unreachable for the application role.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public class RlsTests(PostgresFixture pg)
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private async Task<T> InOrganizationAsync<T>(Guid? organization, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, bool commit = true)
    {
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        if (organization is { } id)
        {
            await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @id, true)", connection, tx);
            set.Parameters.AddWithValue("id", id.ToString());
            await set.ExecuteScalarAsync();
        }

        var result = await work(connection, tx);
        if (commit)
        {
            await tx.CommitAsync();
        }
        else
        {
            await tx.RollbackAsync();
        }

        return result;
    }

    private static async Task<int> InsertRunAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid organization, string step)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO organizations.provisioning_runs (id, organization_id, step, state, started_at) VALUES (@id, @org, @step, 'Pending', now()) ON CONFLICT (organization_id, step) DO NOTHING", c, t);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", organization);
        cmd.Parameters.AddWithValue("step", step);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountRunsAsync(NpgsqlConnection c, NpgsqlTransaction t)
    {
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM organizations.provisioning_runs", c, t);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    // --- T004 (ADR-002 / spike S3 E2): without an organization context RLS returns zero rows and writes fail; another organization's rows are never visible.
    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task Without_an_organization_context_reads_return_nothing_and_writes_fail_and_organizations_never_see_each_other()
    {
        await InOrganizationAsync(OrgA, (c, t) => InsertRunAsync(c, t, OrgA, "keys"));
        await InOrganizationAsync(OrgB, (c, t) => InsertRunAsync(c, t, OrgB, "keys"));

        Assert.Equal(1, await InOrganizationAsync(OrgA, CountRunsAsync));
        Assert.Equal(1, await InOrganizationAsync(OrgB, CountRunsAsync));
        Assert.Equal(0, await InOrganizationAsync(null, CountRunsAsync));
        Assert.Equal(0, await InOrganizationAsync(Guid.CreateVersion7(), CountRunsAsync));

        var noContextWrite = await Assert.ThrowsAsync<PostgresException>(() => InOrganizationAsync(null, (c, t) => InsertRunAsync(c, t, OrgA, "rbac-defaults")));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, noContextWrite.SqlState);
        await Assert.ThrowsAsync<PostgresException>(() => InOrganizationAsync(OrgA, (c, t) => InsertRunAsync(c, t, OrgB, "rbac-defaults"))); // WITH CHECK
    }

    // Pooling: a later request on the same physical connection never sees the previous organization (ADR-002 constraint 1).
    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task A_pooled_connection_never_carries_the_previous_organization_over()
    {
        await using var single = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(pg.AppConnectionString) { MaxPoolSize = 1 }.ConnectionString);
        async Task<long> Count(Guid? org)
        {
            await using var c = await single.OpenConnectionAsync();
            await using var tx = await c.BeginTransactionAsync();
            if (org is { } id)
            {
                await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @id, true)", c, tx);
                set.Parameters.AddWithValue("id", id.ToString());
                await set.ExecuteScalarAsync();
            }

            return await CountRunsAsync(c, tx);
        }

        await InOrganizationAsync(OrgA, (c, t) => InsertRunAsync(c, t, OrgA, "keys"));
        await InOrganizationAsync(OrgB, (c, t) => InsertRunAsync(c, t, OrgB, "keys"));
        Assert.True(await Count(OrgA) >= 1);
        Assert.Equal(0, await Count(null));
        Assert.True(await Count(OrgB) >= 1);
        Assert.Equal(0, await Count(null));
    }

    // --- Platform-scope tables: the application role has no privilege at all; only PlatformScope can reach them.
    [Theory]
    [InlineData("organizations.organizations")]
    [InlineData("organizations.organization_domains")]
    [InlineData("organizations.reserved_slugs")]
    [InlineData("organizations.organization_tombstones")]
    [Trait("FR", "FR-RLM-004")]
    public async Task The_application_role_cannot_read_platform_scope_tables(string table)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => InOrganizationAsync(OrgA, async (c, t) =>
        {
            await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM {table}", c, t);
            return await cmd.ExecuteScalarAsync();
        }));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task The_application_role_cannot_bypass_the_policies()
    {
        async Task Fails(string sql) =>
            await Assert.ThrowsAsync<PostgresException>(() => InOrganizationAsync(OrgA, async (c, t) =>
            {
                await using var cmd = new NpgsqlCommand(sql, c, t);
                return await cmd.ExecuteNonQueryAsync();
            }));

        await Fails("ALTER TABLE organizations.provisioning_runs DISABLE ROW LEVEL SECURITY");
        await Fails("DROP POLICY organization_isolation ON organizations.provisioning_runs");
        await Fails("SET LOCAL ROLE synvro_migrator");
        await Fails("CREATE TABLE organizations.x (id int)");

        // An organization event cannot be turned into an organization-less platform event (WITH CHECK).
        await InOrganizationAsync(OrgA, async (c, t) =>
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id) VALUES (@id, @org, 'test.event', '{}'::jsonb, 'c')", c, t);
            cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
            cmd.Parameters.AddWithValue("org", OrgA);
            return await cmd.ExecuteNonQueryAsync();
        });
        await Fails("UPDATE core.outbox_messages SET organization_id = NULL");
    }
}
