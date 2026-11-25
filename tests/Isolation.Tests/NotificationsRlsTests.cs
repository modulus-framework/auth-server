using Npgsql;

namespace Synvro.Isolation.Tests;

/// <summary>T004 of module 003: <c>notify.deliveries</c> fails closed without an organization and organizations never see each other's rows.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public class NotificationsRlsTests(PostgresFixture pg)
{
    private async Task<T> InOrganizationAsync<T>(Guid? organization, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work)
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
        await tx.CommitAsync();
        return result;
    }

    private static async Task<int> InsertAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid organization)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO notify.deliveries (id, organization_id, template_key, locale, recipient_hash, dedupe_key, status, created_at) VALUES (@id, @org, 'reset', 'en', @hash, 'k', 'Queued', now())", c, t);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", organization);
        cmd.Parameters.AddWithValue("hash", new byte[32]);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(NpgsqlConnection c, NpgsqlTransaction t)
    {
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM notify.deliveries", c, t);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task Deliveries_are_invisible_without_context_and_across_organizations()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        await InOrganizationAsync(a, (c, t) => InsertAsync(c, t, a));
        await InOrganizationAsync(b, (c, t) => InsertAsync(c, t, b));

        Assert.Equal(1, await InOrganizationAsync(a, CountAsync));
        Assert.Equal(1, await InOrganizationAsync(b, CountAsync));
        Assert.Equal(0, await InOrganizationAsync(null, CountAsync));

        var ex = await Assert.ThrowsAsync<PostgresException>(() => InOrganizationAsync(null, (c, t) => InsertAsync(c, t, a)));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
        await Assert.ThrowsAsync<PostgresException>(() => InOrganizationAsync(a, (c, t) => InsertAsync(c, t, b)));
    }
}
