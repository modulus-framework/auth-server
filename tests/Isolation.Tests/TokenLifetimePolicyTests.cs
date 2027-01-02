using Npgsql;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

namespace Synvro.Isolation.Tests;

/// <summary>The token lifetimes an organization chose (FR-OID-005), read from real PostgreSQL.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class TokenLifetimePolicyTests(PostgresFixture pg)
{
    private async Task<Guid> SeedAsync(string settings)
    {
        var id = Guid.CreateVersion7();
        var slug = "tl" + id.ToString("N")[^12..];
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb) VALUES (@id, @s, 'Tl', 'Active', @h, @i, @j::jsonb)", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("s", slug);
        command.Parameters.AddWithValue("h", slug + ".auth.localhost");
        command.Parameters.AddWithValue("i", $"https://{slug}.auth.localhost/");
        command.Parameters.AddWithValue("j", settings);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    [Fact]
    [Trait("FR", "FR-OID-005")]
    [Trait("AS", "AS-OID-07")]
    public async Task The_chosen_lifetimes_are_read_and_an_unreadable_one_fails_closed()
    {
        var policy = new PostgresOrganizationTokenPolicy(pg.App);

        Assert.Equal(TokenLifetimes.None, await policy.ReadAsync(await SeedAsync("{}"), default));
        Assert.Equal(new TokenLifetimes(5, null, 120), await policy.ReadAsync(await SeedAsync("""{"tokens":{"accessTokenMinutes":5,"refreshTokenMinutes":120}}"""), default));
        var broken = await SeedAsync("""{"tokens":{"idTokenMinutes":"short"}}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => policy.ReadAsync(broken, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => policy.ReadAsync(Guid.CreateVersion7(), default));
    }
}
