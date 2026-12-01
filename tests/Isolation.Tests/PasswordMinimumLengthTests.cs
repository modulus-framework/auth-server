using Npgsql;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

namespace Synvro.Isolation.Tests;

/// <summary>The password minimum an organization has in force (FR-USR-003, FR-RLM-005, AS-USR-23), read from real PostgreSQL. Each path that sets a password has its own test beside that path.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class PasswordMinimumLengthTests(PostgresFixture pg)
{
    private async Task<Guid> SeedAsync(string settings)
    {
        var id = Guid.CreateVersion7();
        var slug = "pw" + id.ToString("N")[^12..];
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb) VALUES (@id, @s, 'Pw', 'Active', @h, @i, @j::jsonb)", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("s", slug);
        command.Parameters.AddWithValue("h", slug + ".auth.localhost");
        command.Parameters.AddWithValue("i", $"https://{slug}.auth.localhost/");
        command.Parameters.AddWithValue("j", settings);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-USR-23")]
    [InlineData("""{"password":{"minLength":20}}""", 10, 20)]
    [InlineData("""{"password":{"minLength":10}}""", 10, 12)] // stored before the floor was enforced: never weaker than the baseline
    [InlineData("""{}""", 10, 12)]
    [InlineData("""{"password":{}}""", 12, 12)]
    [InlineData("""{"password":{"minLength":13}}""", 14, 14)] // the platform's own minimum was raised afterwards
    [InlineData("""{}""", 14, 14)]
    public async Task The_minimum_in_force_is_the_strictest_of_baseline_platform_and_organization(string settings, int ceiling, int expected)
    {
        var organization = await SeedAsync(settings);

        Assert.Equal(expected, await new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings(MinPasswordLength: ceiling)).MinimumLengthAsync(organization, default));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-23")]
    [InlineData("""{"password":{"minLength":"twenty"}}""")]
    [InlineData("""{"password":{"minLength":20.5}}""")]
    public async Task An_unreadable_setting_fails_closed(string settings)
    {
        var organization = await SeedAsync(settings);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings()).MinimumLengthAsync(organization, default));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-43")]
    [InlineData("""{}""", null)]
    [InlineData("""{"password":{"minLength":14}}""", null)]
    [InlineData("""{"password":{"expiryDays":30}}""", 30)]
    [InlineData("""{"password":{"expiryDays":365}}""", 365)]
    public async Task The_expiry_in_force_is_the_organizations_setting_and_off_without_one(string settings, int? expected)
    {
        var organization = await SeedAsync(settings);

        Assert.Equal(expected, await new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings()).ExpiryDaysAsync(organization, default));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-44")]
    [InlineData("""{"password":{"expiryDays":29}}""")]
    [InlineData("""{"password":{"expiryDays":366}}""")]
    [InlineData("""{"password":{"expiryDays":90.5}}""")]
    [InlineData("""{"password":{"expiryDays":"90"}}""")]
    [InlineData("""{"password":{"expiryDays":null}}""")]
    public async Task A_stored_expiry_that_is_not_valid_fails_closed(string settings)
    {
        var organization = await SeedAsync(settings);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings()).ExpiryDaysAsync(organization, default));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-43")]
    public async Task Passwords_of_the_Platform_Organization_do_not_expire_whatever_is_stored()
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Slugs are unique, so the row is read back by a policy that sees only committed data: use the one other tests may have made, or make it.
        await using (var seed = new NpgsqlCommand("INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb) VALUES (gen_random_uuid(), 'platform', 'Platform', 'Active', 'platform.pw.localhost', 'https://platform.pw.localhost/', '{}') ON CONFLICT DO NOTHING", connection, transaction))
        {
            await seed.ExecuteNonQueryAsync();
        }

        await using (var set = new NpgsqlCommand("UPDATE organizations.organizations SET settings_jsonb = '{\"password\":{\"expiryDays\":30}}' WHERE slug = 'platform' RETURNING id", connection, transaction))
        {
            var platform = (Guid)(await set.ExecuteScalarAsync())!;
            await transaction.CommitAsync();

            Assert.Null(await new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings()).ExpiryDaysAsync(platform, default));
        }
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-23")]
    public async Task An_unknown_organization_fails_closed() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings()).MinimumLengthAsync(Guid.CreateVersion7(), default));

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-33")]
    [InlineData("""{}""", 5)]
    [InlineData("""{"password":{"historyCount":12}}""", 12)]
    [InlineData("""{"password":{"historyCount":3}}""", 5)] // stored before it was a setting: never weaker than the baseline
    [InlineData("""{"password":{"historyCount":100}}""", 24)]
    public async Task The_history_in_force_is_between_the_baseline_and_the_ceiling(string settings, int expected)
    {
        var organization = await SeedAsync(settings);

        Assert.Equal(expected, (await new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings()).RulesAsync(organization, default)).HistoryCount);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-34")]
    public async Task The_rules_carry_the_organizations_slug_and_name_and_its_minimum()
    {
        var organization = await SeedAsync("""{"password":{"minLength":18}}""");

        var rules = await new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings()).RulesAsync(organization, default);

        Assert.Equal(18, rules.MinimumLength);
        Assert.Equal(["pw" + organization.ToString("N")[^12..], "Pw"], rules.Names);
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-33")]
    [InlineData("""{"password":{"historyCount":"ten"}}""")]
    [InlineData("""{"password":{"historyCount":7.5}}""")]
    public async Task An_unreadable_history_setting_fails_closed(string settings)
    {
        var organization = await SeedAsync(settings);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new PostgresOrganizationPasswordPolicy(pg.App, new PlatformCeilings()).RulesAsync(organization, default));
    }
}

/// <summary>A minimum a test chooses, for the harnesses whose organizations have no row.</summary>
internal sealed class TestPasswordPolicy : IOrganizationPasswordPolicy
{
    public int Minimum { get; set; } = IOrganizationPasswordPolicy.Floor;

    public int PlatformMinimumLength => IOrganizationPasswordPolicy.Floor;

    public int History { get; set; } = IOrganizationPasswordPolicy.HistoryFloor;

    public string[] Names { get; set; } = [];

    /// <summary>Days for one organization only, so that a test changes nothing for the others.</summary>
    public Dictionary<Guid, int> Expiry { get; } = [];

    public HashSet<Guid> UnreadableExpiry { get; } = [];

    public Task<int?> ExpiryDaysAsync(Guid organizationId, CancellationToken cancellationToken) =>
        UnreadableExpiry.Contains(organizationId)
            ? Task.FromException<int?>(new InvalidOperationException("A password setting of the organization is not valid."))
            : Task.FromResult(Expiry.TryGetValue(organizationId, out var days) ? days : (int?)null);

    public Task<int> MinimumLengthAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Minimum);

    public Task<OrganizationPasswordRules> RulesAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(new OrganizationPasswordRules(Minimum, History, Names));
}
