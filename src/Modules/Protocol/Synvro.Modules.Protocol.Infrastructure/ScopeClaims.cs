using OpenIddict.Abstractions;
using Synvro.Modules.UsersCredentials.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Standard claims by scope (FR-OID-004): <c>profile</c> gives name, preferred_username, locale and zoneinfo; <c>email</c> gives email and email_verified. A claim appears only when its
/// scope was granted, and empty values are left out. Nothing else is ever released (deny by default).
/// </summary>
public static class ScopeClaims
{
    public static IReadOnlyDictionary<string, string> For(UserProfile profile, IEnumerable<string> grantedScopes)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var scopes = grantedScopes.ToHashSet(StringComparer.Ordinal);
        var claims = new Dictionary<string, string>();
        if (scopes.Contains(Scopes.Profile))
        {
            Add(claims, Claims.Name, profile.DisplayName);
            Add(claims, Claims.PreferredUsername, profile.Username);
            Add(claims, Claims.Locale, profile.Locale);
            Add(claims, Claims.Zoneinfo, profile.TimeZone);
        }

        if (scopes.Contains(Scopes.Email) && profile.Email is { Length: > 0 } email)
        {
            claims[Claims.Email] = email;
            claims[Claims.EmailVerified] = profile.EmailVerified ? "true" : "false";
        }

        return claims;
    }

    private static void Add(Dictionary<string, string> claims, string type, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            claims[type] = value;
        }
    }
}
