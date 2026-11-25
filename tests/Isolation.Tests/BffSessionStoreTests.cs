using Npgsql;
using Synvro.Bff;

namespace Synvro.Isolation.Tests;

/// <summary>The Console's server-side sessions on a real PostgreSQL (FR-CON-001): shared by every instance, isolated by organization, removed when ended or expired.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class BffSessionStoreTests(PostgresFixture pg)
{
    private static byte[] Hash() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    private async Task<long> RowsAsync(byte[] hash)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM bff.sessions WHERE id_hash = @h", connection);
        cmd.Parameters.AddWithValue("h", hash);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    public async Task A_session_is_found_only_in_its_organization_until_it_expires_or_is_removed()
    {
        var store = new PostgresBffSessionStore(pg.App);
        var (organization, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (id, expired) = (Hash(), Hash());
        var now = DateTimeOffset.UtcNow;
        await store.AddAsync(organization, expired, [9], now.AddHours(-2), now.AddHours(-1), default);

        await store.AddAsync(organization, id, [1, 2, 3], now, now.AddMinutes(10), default);

        Assert.Equal(0, await RowsAsync(expired)); // adding a session removes expired ones, which still hold sealed tokens
        Assert.Equal([1, 2, 3], await store.FindAsync(organization, id, now, default));
        Assert.Null(await store.FindAsync(other, id, now, default));
        Assert.Null(await store.FindAsync(organization, id, now.AddMinutes(10), default));
        await store.RemoveAsync(other, id, default);
        Assert.Equal(1, await RowsAsync(id));
        await store.RemoveAsync(organization, id, default);
        Assert.Equal(0, await RowsAsync(id));
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    public async Task The_application_role_sees_no_session_without_an_organization()
    {
        var store = new PostgresBffSessionStore(pg.App);
        var now = DateTimeOffset.UtcNow;
        await store.AddAsync(Guid.CreateVersion7(), Hash(), [1], now, now.AddMinutes(10), default);

        await using var connection = await pg.App.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM bff.sessions", connection);

        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }
}
