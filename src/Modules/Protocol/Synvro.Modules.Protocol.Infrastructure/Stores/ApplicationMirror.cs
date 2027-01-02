using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure.Stores;

/// <summary>
/// FR-APP-007: module 008 owns applications; OpenIddict's token and authorization rows need an application row to point at, so each application is mirrored into
/// <c>protocol.oidc_applications</c> the first time it is seen and refreshed when it changes. The mirror never holds a secret: client authentication is done by module 008
/// (OpenIddict's own secret and permission checks are switched off in <see cref="ProtocolExtensions"/>), so the mirrored client type only decides which OpenIddict checks run.
/// </summary>
public sealed class ApplicationMirror(ProtocolDbContext db)
{
    /// <summary>Returns the id of the mirror row for <paramref name="application"/> in the current organization, creating or updating it.</summary>
    public async Task<Guid> EnsureAsync(Guid organizationId, ProtocolApplication application, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(application);
        var row = await db.Set<OidcApplication>().SingleOrDefaultAsync(a => a.OrganizationId == organizationId && a.ClientId == application.ClientId, cancellationToken);
        var redirects = JsonSerializer.Serialize(application.RedirectUris);
        if (row is null)
        {
            row = new OidcApplication
            {
                Id = Guid.CreateVersion7(),
                OrganizationId = organizationId,
                ClientId = application.ClientId,
                ClientType = OpenIddictConstants.ClientTypes.Public,
                ConsentType = OpenIddictConstants.ConsentTypes.Implicit,
                RedirectUris = redirects,
                JsonWebKeySet = application.PublicKeys,
            };
            db.Add(row);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Lost a race with a concurrent first request: the other row is the mirror.
                db.Entry(row).State = EntityState.Detached;
                return (await db.Set<OidcApplication>().SingleAsync(a => a.OrganizationId == organizationId && a.ClientId == application.ClientId, cancellationToken)).Id;
            }

            return row.Id;
        }

        // The keys an assertion is checked against: a revoked key must be gone here before the request is authenticated.
        if (row.RedirectUris != redirects || row.JsonWebKeySet != application.PublicKeys)
        {
            row.RedirectUris = redirects;
            row.JsonWebKeySet = application.PublicKeys;
            await db.SaveChangesAsync(cancellationToken);
        }

        return row.Id;
    }
}
