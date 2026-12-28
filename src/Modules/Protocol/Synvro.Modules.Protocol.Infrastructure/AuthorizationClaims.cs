using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.Abstractions;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>The <c>roles</c>, <c>permissions</c> and <c>groups</c> claims of a person (FR-OID-004, FR-AZ-001). Without module 013 there are none (deny by default).</summary>
public static class AuthorizationClaims
{
    public static async Task<IReadOnlyDictionary<string, string[]>> ForAsync(
        IServiceProvider services, Guid organizationId, Guid userId, IEnumerable<string> grantedScopes, CancellationToken cancellationToken)
    {
        var scopes = grantedScopes.ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!(scopes.Contains(ClaimScopes.Roles) || scopes.Contains(ClaimScopes.Permissions) || scopes.Contains(ClaimScopes.Groups))
            || services.GetService(typeof(IClaimsResolver)) is not IClaimsResolver resolver)
        {
            return result;
        }

        var claims = await resolver.ResolveAsync(organizationId, userId, scopes, cancellationToken);
        Add(ClaimScopes.Roles, claims.Roles);
        Add(ClaimScopes.Permissions, claims.Permissions);
        Add(ClaimScopes.Groups, claims.Groups);
        Add(ClaimScopes.OmittedClaim, claims.Omitted);
        return result;

        void Add(string type, IReadOnlyList<string>? values)
        {
            if (values is { Count: > 0 })
            {
                result[type] = [.. values];
            }
        }
    }

    /// <summary>Adds each claim as a JSON array, also when it holds one value, to the access and the ID token.</summary>
    public static void AddTo(ClaimsIdentity identity, IReadOnlyDictionary<string, string[]> claims)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(claims);
        foreach (var (type, values) in claims)
        {
            identity.RemoveClaims(type);
            // A claim typed as a JSON array is written as one even when it holds a single value.
            var claim = new Claim(type, JsonSerializer.Serialize(values), JsonClaimValueTypes.JsonArray);
            claim.SetDestinations(OpenIddictConstants.Destinations.AccessToken, OpenIddictConstants.Destinations.IdentityToken);
            identity.AddClaim(claim);
        }
    }
}
