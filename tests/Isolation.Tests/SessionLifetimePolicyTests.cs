using Npgsql;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

namespace Synvro.Isolation.Tests;

/// <summary>The session lifetime an organization has in force (FR-SES-002, FR-RLM-005, AS-SES-18), read from real PostgreSQL.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class SessionLifetimePolicyTests(PostgresFixture pg)
{
    private async Task<Guid> SeedAsync(string settings)
    {
        var id = Guid.CreateVersion7();
        var slug = "sl" + id.ToString("N")[^12..];
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb) VALUES (@id, @s, 'Sl', 'Active', @h, @i, @j::jsonb)", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("s", slug);
        command.Parameters.AddWithValue("h", slug + ".auth.localhost");
        command.Parameters.AddWithValue("i", $"https://{slug}.auth.localhost/");
        command.Parameters.AddWithValue("j", settings);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    [Theory]
    [Trait("FR", "FR-SES-002")]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-SES-18")]
    [InlineData("""{"session":{"absoluteLifetimeMinutes":90}}""", 43200, 90)]
    [InlineData("""{}""", 43200, 720)]
    [InlineData("""{"session":{}}""", 43200, 720)]
    [InlineData("""{"session":{"absoluteLifetimeMinutes":2000}}""", 1440, 1440)] // the platform's ceiling was lowered afterwards
    [InlineData("""{}""", 480, 480)]
    public async Task The_lifetime_in_force_is_the_organization_setting_within_the_platform_ceiling(string settings, int ceiling, int expected)
    {
        var organization = await SeedAsync(settings);

        var lifetime = await new PostgresOrganizationSessionPolicy(pg.App, new PlatformCeilings(MaxSessionLifetimeMinutes: ceiling)).AbsoluteLifetimeAsync(organization, default);

        Assert.Equal(TimeSpan.FromMinutes(expected), lifetime);
    }

    [Theory]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-18")]
    [InlineData("""{"session":{"absoluteLifetimeMinutes":"long"}}""")]
    [InlineData("""{"session":{"absoluteLifetimeMinutes":1.5}}""")]
    [InlineData("""{"session":{"absoluteLifetimeMinutes":0}}""")]
    [InlineData("""{"session":{"absoluteLifetimeMinutes":-5}}""")]
    public async Task An_unreadable_setting_fails_closed(string settings)
    {
        var organization = await SeedAsync(settings);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new PostgresOrganizationSessionPolicy(pg.App, new PlatformCeilings()).AbsoluteLifetimeAsync(organization, default));
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-18")]
    public async Task An_unknown_organization_fails_closed() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PostgresOrganizationSessionPolicy(pg.App, new PlatformCeilings()).AbsoluteLifetimeAsync(Guid.CreateVersion7(), default));
}

/// <summary>A lifetime a test chooses, for the harnesses whose organizations have no row.</summary>
internal sealed class TestSessionPolicy : IOrganizationSessionPolicy
{
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(IOrganizationSessionPolicy.DefaultAbsoluteMinutes);

    public Task<TimeSpan> AbsoluteLifetimeAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Lifetime);
}
