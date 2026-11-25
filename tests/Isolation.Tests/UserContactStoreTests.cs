using Npgsql;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The contact lookup behind the MFA reset notice (FR-MFA-004, AS-MFA-05) on a real PostgreSQL with RLS: only a verified address, never another organization's user.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class UserContactStoreTests(PostgresFixture pg)
{
    private async Task<Guid> SeedAsync(Guid org, string username, bool verified, string? locale = "fr")
    {
        var id = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name, locale) VALUES (@id, @org, @u, 'Active', 'Ada', @l)", ("id", id), ("org", org), ("u", username), ("l", (object?)locale ?? DBNull.Value));
        await ExecAsync(
            verified
                ? "INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@e, @org, @id, @m, @m, true, now())"
                : "INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary) VALUES (@e, @org, @id, @m, @m, true)",
            ("e", Guid.CreateVersion7()), ("org", org), ("id", id), ("m", $"{username}@mail.example"));
        return id;
    }

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-05")]
    public async Task A_verified_address_and_locale_are_found_for_the_users_own_organization_only()
    {
        var org = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var user = await SeedAsync(org, "ada", verified: true);
        var store = new PostgresUserContactStore(pg.App);

        var found = await store.FindAsync(org, user, default);

        Assert.Equal("ada@mail.example", found?.Email);
        Assert.Equal("fr", found?.Locale);
        Assert.Null(await store.FindAsync(other, user, default)); // another organization cannot see this user
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public async Task An_unverified_address_is_not_used_and_a_missing_locale_is_null()
    {
        var org = Guid.CreateVersion7();
        var unverified = await SeedAsync(org, "bob", verified: false);
        var noLocale = await SeedAsync(org, "eve", verified: true, locale: null);
        var store = new PostgresUserContactStore(pg.App);

        Assert.Null(await store.FindAsync(org, unverified, default));
        var found = await store.FindAsync(org, noLocale, default);
        Assert.NotNull(found);
        Assert.Null(found.Locale);
        Assert.Null(await store.FindAsync(org, Guid.CreateVersion7(), default));
    }
}
