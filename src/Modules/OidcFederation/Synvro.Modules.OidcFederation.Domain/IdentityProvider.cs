using System.Text.RegularExpressions;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OidcFederation.Domain;

/// <summary>What happens at the first sign-in of an external account that is linked to nobody (FR-FED-003).</summary>
public static class FirstLoginPolicy
{
    public const string LinkExisting = "link-existing-after-verified-email";

    public const string Create = "create";

    public const string Deny = "deny";

    public static bool IsValid(string? value) => value is LinkExisting or Create or Deny;
}

/// <summary>A provider as it is being registered; the client secret is handled apart and never enters the domain.</summary>
public sealed record ProviderDefinition(string? Alias, string? DisplayName, string? Type, string? Issuer, string? ClientId, IReadOnlyList<string>? Scopes, string? FirstLoginPolicy, bool Enabled = true,
    string? DiscoveryUrl = null);

/// <summary>The part of a provider's discovery document that sign-in relies on.</summary>
public sealed record ProviderMetadata(string? Issuer, string? AuthorizationEndpoint, string? TokenEndpoint, string? JwksUri, string? UserInfoEndpoint,
    IReadOnlyList<string>? ResponseTypes, IReadOnlyList<string>? CodeChallengeMethods, IReadOnlyList<string>? IdTokenAlgorithms, IReadOnlyList<string>? TokenEndpointAuthMethods);

/// <summary>An external OIDC provider of one organization (FR-FED-001).</summary>
public sealed partial record IdentityProvider(Guid Id, string Alias, string DisplayName, string Type, string Issuer, string DiscoveryUrl, string ClientId, IReadOnlyList<string> Scopes,
    string FirstLoginPolicy, bool Enabled)
{
    public const string GoogleIssuer = "https://accounts.google.com";

    /// <summary>ID token signatures that are accepted: asymmetric only.</summary>
    public static readonly IReadOnlyList<string> SigningAlgorithms = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"];

    private static readonly string[] Types = ["oidc", "google", "entra", "synvro"];

    /// <summary>Entra's shared endpoints accept accounts of any tenant, so their issuer cannot be checked.</summary>
    private static readonly string[] SharedEntraTenants = ["common", "organizations", "consumers"];

    public static Result<IdentityProvider> Create(Guid id, ProviderDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Alias is not { } alias || !AliasPattern().IsMatch(alias))
        {
            return Invalid("idp.alias_invalid", "The alias is 1 to 40 lower-case letters, digits and hyphens, not starting or ending with a hyphen.");
        }

        var name = definition.DisplayName?.Trim();
        if (name is null or { Length: 0 or > 100 } || name.Any(char.IsControl))
        {
            return Invalid("idp.display_name_invalid", "A display name of at most 100 characters is required.");
        }

        if (definition.Type is not { } type || !Types.Contains(type))
        {
            return Invalid("idp.type_invalid", "The type is oidc, google, entra or synvro.");
        }

        var issuer = type == "google" ? definition.Issuer ?? GoogleIssuer : definition.Issuer;
        if (issuer is null || !IsPlainHttps(issuer) || (type == "google" && issuer != GoogleIssuer)
            || (type == "entra" && new Uri(issuer).Segments.Any(s => SharedEntraTenants.Contains(s.Trim('/'), StringComparer.OrdinalIgnoreCase))))
        {
            return Invalid("idp.issuer_invalid", "The issuer is the provider's own https address, without user, query or fragment; for Microsoft Entra ID, that of your tenant.");
        }

        var discovery = definition.DiscoveryUrl ?? issuer.TrimEnd('/') + "/.well-known/openid-configuration";
        if (!IsPlainHttps(discovery))
        {
            return Invalid("idp.discovery_url_invalid", "The discovery address is an https address without user, query or fragment.");
        }

        var clientId = definition.ClientId;
        if (clientId is null or { Length: 0 or > 255 } || clientId.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            return Invalid("idp.client_id_invalid", "The client id the provider gave is required.");
        }

        var requested = definition.Scopes ?? ["openid", "email", "profile"];
        if (requested.Count > 20 || requested.Any(s => s is null || !ScopePattern().IsMatch(s)))
        {
            return Invalid("idp.scope_invalid", "A scope has no spaces, quotes or backslashes, and there are at most 20.");
        }

        var policy = definition.FirstLoginPolicy ?? Domain.FirstLoginPolicy.Deny;
        if (!Domain.FirstLoginPolicy.IsValid(policy))
        {
            return Invalid("idp.first_login_policy_invalid", "The first sign-in policy is link-existing-after-verified-email, create or deny.");
        }

        string[] scopes = [.. requested.Prepend("openid").Distinct(StringComparer.Ordinal)];
        return Result.Success(new IdentityProvider(id, alias, name, type, issuer, discovery, clientId, scopes, policy, definition.Enabled));
    }

    /// <summary>Whether the provider's metadata is usable: the issuer it names is exactly the configured one (AB-07), its endpoints are https and it does the code flow with PKCE.</summary>
    public Result Check(ProviderMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.Issuer != Issuer)
        {
            return Result.Failure(Error.Validation("idp.discovery_issuer_mismatch", "The provider names another issuer than the configured one."));
        }

        if (metadata is not { AuthorizationEndpoint: { } authorize, TokenEndpoint: { } token, JwksUri: { } keys }
            || !IsHttps(authorize) || !IsHttps(token) || !IsHttps(keys) || (metadata.UserInfoEndpoint is { } userInfo && !IsHttps(userInfo)))
        {
            return Result.Failure(Error.Validation("idp.discovery_invalid", "The provider's metadata lacks an https authorization, token or key address."));
        }

        var codeFlow = metadata.ResponseTypes?.Contains("code") == true;
        var pkce = metadata.CodeChallengeMethods is null || metadata.CodeChallengeMethods.Contains("S256"); // not every provider that does PKCE says so
        var signing = metadata.IdTokenAlgorithms?.Intersect(SigningAlgorithms).Any() == true;
        return codeFlow && pkce && signing
            ? Result.Success()
            : Result.Failure(Error.Validation("idp.discovery_unsupported", "The provider does not offer the authorization code flow with PKCE and an asymmetric ID token signature."));
    }

    private static Result<IdentityProvider> Invalid(string code, string message) => Result.Failure<IdentityProvider>(Error.Validation(code, message));

    private static bool IsHttps(string value) => value.Length <= 2048 && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;

    private static bool IsPlainHttps(string value) => IsHttps(value) && !value.Contains('?', StringComparison.Ordinal) && !value.Contains('#', StringComparison.Ordinal);

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,38}[a-z0-9])?\\z")]
    private static partial Regex AliasPattern();

    [GeneratedRegex("^[\\x21\\x23-\\x5B\\x5D-\\x7E]{1,100}\\z")]
    private static partial Regex ScopePattern();
}
