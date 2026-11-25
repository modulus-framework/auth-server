using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Synvro.Spikes.S1;

public sealed class OrgApplication : OpenIddictEntityFrameworkCoreApplication<Guid, OrgAuthorization, OrgToken>
{
    public Guid OrganizationId { get; set; }
}

public sealed class OrgAuthorization : OpenIddictEntityFrameworkCoreAuthorization<Guid, OrgApplication, OrgToken>
{
    public Guid OrganizationId { get; set; }
}

public sealed class OrgScope : OpenIddictEntityFrameworkCoreScope<Guid>
{
    public Guid OrganizationId { get; set; }
}

public sealed class OrgToken : OpenIddictEntityFrameworkCoreToken<Guid, OrgApplication, OrgAuthorization>
{
    public Guid OrganizationId { get; set; }
}

/// <summary>Current organization for the data layer (stub for IOrganizationContext). Null means "no context": the filter then matches nothing.</summary>
public sealed class DataOrg
{
    public Guid? OrganizationId { get; set; }
}

public sealed class OrgDbContext(DbContextOptions<OrgDbContext> options, DataOrg org) : DbContext(options)
{
    public Guid? CurrentOrganization => org.OrganizationId;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.UseOpenIddict<OrgApplication, OrgAuthorization, OrgScope, OrgToken, Guid>();

        modelBuilder.Entity<OrgApplication>(e =>
        {
            // Default model has a unique index on ClientId alone; the spike replaces it with (organization_id, client_id).
            var global = e.Metadata.GetIndexes().Where(i => i.IsUnique && i.Properties.Count == 1 && i.Properties[0].Name == nameof(OrgApplication.ClientId)).ToList();
            foreach (var i in global)
            {
                e.Metadata.RemoveIndex(i);
            }

            e.HasIndex(a => new { a.OrganizationId, a.ClientId }).IsUnique();
            e.HasQueryFilter(a => a.OrganizationId == CurrentOrganization);
        });
        modelBuilder.Entity<OrgAuthorization>().HasQueryFilter(a => a.OrganizationId == CurrentOrganization);
        modelBuilder.Entity<OrgScope>(e =>
        {
            var global = e.Metadata.GetIndexes().Where(i => i.IsUnique && i.Properties.Count == 1 && i.Properties[0].Name == nameof(OrgScope.Name)).ToList();
            foreach (var i in global)
            {
                e.Metadata.RemoveIndex(i);
            }

            e.HasIndex(s => new { s.OrganizationId, s.Name }).IsUnique();
            e.HasQueryFilter(s => s.OrganizationId == CurrentOrganization);
        });
        modelBuilder.Entity<OrgToken>().HasQueryFilter(t => t.OrganizationId == CurrentOrganization);
    }
}
