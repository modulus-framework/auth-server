using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using OpenIddict.Abstractions;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// The claims the granted scopes add by their mappings (FR-APP-005, AS-APP-34, AS-APP-35). Read at every issue, so a changed mapping or attribute is seen at the next one. An attribute the
/// person lacks gives no claim; without a person (a machine client) only the constants are added.
/// </summary>
public static class ScopeMappedClaims
{
    public static async Task<IReadOnlyDictionary<string, JsonElement>> ForAsync(
        IServiceProvider services, Guid organizationId, Guid? userId, IEnumerable<string> grantedScopes, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (services.GetService(typeof(IScopeClaimDirectory)) is not IScopeClaimDirectory directory)
        {
            return result;
        }

        var mappings = await directory.ForScopesAsync(organizationId, [.. grantedScopes], cancellationToken);
        var attributes = userId is { } user && mappings.Any(m => m.Attribute is not null) && services.GetService(typeof(IUserAttributeReader)) is IUserAttributeReader reader
            ? await reader.ReadAsync(organizationId, user, cancellationToken)
            : null;
        foreach (var mapping in mappings)
        {
            if (mapping.ValueJson is { } constant)
            {
                result[mapping.Claim] = JsonSerializer.Deserialize<JsonElement>(constant);
            }
            else if (attributes is not null && attributes.TryGetValue(mapping.Attribute!, out var value) && Carries(value))
            {
                result[mapping.Claim] = value;
            }
        }

        return result;
    }

    /// <summary>Adds each claim with its JSON type to the given destinations.</summary>
    public static void AddTo(ClaimsIdentity identity, IReadOnlyDictionary<string, JsonElement> claims, params string[] destinations)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(claims);
        foreach (var (type, value) in claims)
        {
            identity.RemoveClaims(type);
            var claim = value.ValueKind switch
            {
                JsonValueKind.String => new Claim(type, value.GetString()!, ClaimValueTypes.String),
                JsonValueKind.True or JsonValueKind.False => new Claim(type, value.GetBoolean() ? "true" : "false", ClaimValueTypes.Boolean),
                _ => value.TryGetInt64(out var whole)
                    ? new Claim(type, whole.ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64)
                    : new Claim(type, value.GetDouble().ToString("R", CultureInfo.InvariantCulture), ClaimValueTypes.Double),
            };
            claim.SetDestinations(destinations);
            identity.AddClaim(claim);
        }
    }

    // Only what a claim can carry: a non-empty text, a boolean or a finite number.
    private static bool Carries(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => true,
        JsonValueKind.Number => value.TryGetInt64(out _) || (value.TryGetDouble(out var number) && double.IsFinite(number)),
        JsonValueKind.String => value.GetString()!.Length > 0,
        _ => false,
    };
}
