using Microsoft.EntityFrameworkCore;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Protocol.Infrastructure.Stores;

/// <summary>
/// The OpenIddict stores of module 007 (FR-OID-008). Every entity carries <c>organization_id</c> and a global query filter on the organization of the request; without an organization
/// the filter matches nothing (fails closed, Constitution I). PostgreSQL row-level security is the second layer (see <see cref="OrganizationConnectionInterceptor"/>).
/// </summary>
public sealed class ProtocolDbContext(DbContextOptions<ProtocolDbContext> options, IOrganizationContextAccessor organization) : DbContext(options)
{
    /// <summary>Read by the query filters; null when there is no organization context.</summary>
    public Guid? CurrentOrganization => organization.Current?.OrganizationId.Value;

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampOrganization();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampOrganization();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>OpenIddict's managers create entities without knowing about organizations: every new row gets the organization of the request, and without one nothing is written.</summary>
    private void StampOrganization()
    {
        foreach (var entry in ChangeTracker.Entries().Where(e => e.State == EntityState.Added))
        {
            var property = entry.Metadata.FindProperty("OrganizationId");
            if (property is null)
            {
                continue;
            }

            var current = CurrentOrganization ?? throw new OrganizationContextMissingException();
            if ((Guid)(entry.Property("OrganizationId").CurrentValue ?? Guid.Empty) is var existing && existing != Guid.Empty && existing != current)
            {
                throw new InvalidOperationException("A row of another organization cannot be written.");
            }

            entry.Property("OrganizationId").CurrentValue = current;
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema("protocol");
        modelBuilder.UseOpenIddict<OidcApplication, OidcAuthorization, OidcScope, OidcToken, Guid>();

        modelBuilder.Entity<OidcApplication>(e =>
        {
            ReplaceGlobalUniqueIndex(e, nameof(OidcApplication.ClientId));
            e.HasIndex(a => new { a.OrganizationId, a.ClientId }).IsUnique();
            e.HasQueryFilter(a => a.OrganizationId == CurrentOrganization);
        });
        modelBuilder.Entity<OidcAuthorization>().HasQueryFilter(a => a.OrganizationId == CurrentOrganization);
        modelBuilder.Entity<OidcScope>(e =>
        {
            ReplaceGlobalUniqueIndex(e, nameof(OidcScope.Name));
            e.HasIndex(s => new { s.OrganizationId, s.Name }).IsUnique();
            e.HasQueryFilter(s => s.OrganizationId == CurrentOrganization);
        });
        modelBuilder.Entity<OidcToken>().HasQueryFilter(t => t.OrganizationId == CurrentOrganization);
        modelBuilder.Entity<ConsumedTokenRow>(e =>
        {
            e.ToTable("consumed_tokens");
            e.HasKey(r => new { r.OrganizationId, r.TokenId });
            e.HasQueryFilter(r => r.OrganizationId == CurrentOrganization);
        });
        modelBuilder.Entity<PendingLogoutRow>(e =>
        {
            e.ToTable("pending_logouts");
            e.HasKey(r => r.Id);
            e.HasQueryFilter(r => r.OrganizationId == CurrentOrganization);
        });
        modelBuilder.Entity<BackchannelLogoutRow>(e =>
        {
            e.ToTable("backchannel_logout_deliveries");
            e.HasKey(r => r.Id);
            e.HasQueryFilter(r => r.OrganizationId == CurrentOrganization);
        });

        // snake_case tables and columns (project convention), see migration 0002.
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            entity.SetTableName(ToSnake(entity.GetTableName()!).Replace("open_iddict_", "oidc_", StringComparison.Ordinal));
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnake(property.Name));
            }
        }
    }

    // The default model makes ClientId and scope Name unique across the whole table; uniqueness is per organization (BRS-v1.1 A-03).
    private static void ReplaceGlobalUniqueIndex(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder entity, string property)
    {
        foreach (var index in entity.Metadata.GetIndexes().Where(i => i.IsUnique && i.Properties.Count == 1 && i.Properties[0].Name == property).ToList())
        {
            entity.Metadata.RemoveIndex(index);
        }
    }

    internal static string ToSnake(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0 && !char.IsUpper(name[i - 1]))
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.ToString();
    }
}
