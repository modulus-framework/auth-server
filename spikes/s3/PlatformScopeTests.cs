using Npgsql;

namespace Synvro.Spikes.S3;

[Trait("Spike", "S3")]
public class PlatformScopeTests(PgFixture pg) : IClassFixture<PgFixture>
{
    private static async Task<long> CountAsync(NpgsqlConnection c, NpgsqlTransaction t, string table)
    {
        await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM {table}", c, t);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    // E7: cross-organization read works inside the scope, the same code without it sees nothing, and entering the scope is audited in the same transaction.
    [Fact]
    public async Task E7_platform_scope_reads_all_organizations_and_audits_entry_in_the_same_transaction()
    {
        await using var app = pg.AppSource();
        var all = (long)PgFixture.OrganizationCount * PgFixture.ItemsPerOrganization;

        Assert.Equal(0, await OrganizationDb.InOrganizationAsync(app, null, (c, t) => CountAsync(c, t, "items")));
        Assert.Equal(all, await OrganizationDb.InPlatformScopeAsync(app, "retention", (c, t) => CountAsync(c, t, "items")));

        Assert.Equal(1, await OrganizationDb.InOrganizationAsync(app, OrganizationDb.PlatformOrganization, (c, t) => CountAsync(c, t, "audit")));
    }

    // E7: a rolled back scope leaves no audit row (audit shares the transaction), writes through the scope are impossible, and the scope does not leak to the next request.
    [Fact]
    public async Task E7_scope_is_transaction_bound_read_only_and_cannot_be_escalated()
    {
        await using var app = pg.AppSource("Maximum Pool Size=1");
        var before = await OrganizationDb.InOrganizationAsync(app, OrganizationDb.PlatformOrganization, (c, t) => CountAsync(c, t, "audit"));

        await OrganizationDb.InPlatformScopeAsync(app, "rolled-back", (c, t) => CountAsync(c, t, "items"), commit: false);
        Assert.Equal(before, await OrganizationDb.InOrganizationAsync(app, OrganizationDb.PlatformOrganization, (c, t) => CountAsync(c, t, "audit")));

        var ex = await Assert.ThrowsAsync<PostgresException>(() => OrganizationDb.InPlatformScopeAsync(app, "write", async (c, t) =>
        {
            await using var cmd = new NpgsqlCommand("DELETE FROM items", c, t);
            return await cmd.ExecuteNonQueryAsync();
        }));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);

        Assert.Equal(0, await OrganizationDb.InOrganizationAsync(app, null, (c, t) => CountAsync(c, t, "items"))); // next request on the same connection: no scope left

        await Assert.ThrowsAsync<PostgresException>(() => OrganizationDb.InOrganizationAsync(app, null, async (c, t) =>
        {
            await using var cmd = new NpgsqlCommand("SET LOCAL ROLE synvro_migrator", c, t);
            return await cmd.ExecuteNonQueryAsync();
        }));
    }
}
