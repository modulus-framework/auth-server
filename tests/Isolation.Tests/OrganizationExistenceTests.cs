using Npgsql;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

namespace Synvro.Isolation.Tests;

/// <summary>The existence check a platform command uses for the organization named in its route (FR-SES-013): an organization whose erasure has started counts as gone.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
[Trait("FR", "FR-SES-013")]
public sealed class OrganizationExistenceTests(PostgresFixture pg)
{
    private async Task<Guid> OrganizationAsync(bool erasing)
    {
        var id = Guid.CreateVersion7();
        var slug = "ex" + id.ToString("N")[^10..];
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            $"INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer{(erasing ? ", erasure_started_at" : string.Empty)}) VALUES (@id, @slug, 'Ex', 'Active', @host, @issuer{(erasing ? ", now()" : string.Empty)})",
            c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", slug);
        cmd.Parameters.AddWithValue("host", slug + ".auth.localhost");
        cmd.Parameters.AddWithValue("issuer", $"https://{slug}.auth.localhost/");
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    [Fact]
    [Trait("AS", "AS-SES-27")]
    public async Task An_organization_exists_unless_it_is_unknown_or_under_erasure()
    {
        var existence = new PostgresOrganizationLister(pg.App);

        Assert.True(await existence.ExistsAsync(await OrganizationAsync(erasing: false), default));
        Assert.False(await existence.ExistsAsync(await OrganizationAsync(erasing: true), default));
        Assert.False(await existence.ExistsAsync(Guid.CreateVersion7(), default));
    }
}
