using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Applications.Domain;

/// <summary>Application types of FR-APP-001.</summary>
public enum ApplicationType
{
    Web,
    Spa,
    Native,
    Mobile,
    M2m,
    Service,
    Api,
}

public enum ApplicationStatus
{
    Active,
    Disabled,

    /// <summary>Kept for the record: the client id is never used again. Terminal; only erasing the organization removes the row.</summary>
    Deleted,
}

/// <summary>States of a credential (docs/architecture/state-machines.md).</summary>
public enum CredentialState
{
    Active,
    Expiring,
    Expired,
    Revoked,
}

public static class GrantTypes
{
    public const string AuthorizationCode = "authorization_code";
    public const string RefreshToken = "refresh_token";
    public const string ClientCredentials = "client_credentials";
}

public static class ApplicationTypes
{
    public static string ToWire(ApplicationType type) => type.ToString().ToLowerInvariant();

    public static bool TryParse(string? value, out ApplicationType type)
    {
        type = default;
        return value is not null && Enum.TryParse(value, ignoreCase: true, out type) && Enum.IsDefined(type) && !value.All(char.IsDigit);
    }

    /// <summary>SPA, native and mobile clients are public: they cannot keep a secret (AS-APP-01).</summary>
    public static bool AllowsSecret(ApplicationType type) => type is ApplicationType.Web or ApplicationType.M2m or ApplicationType.Service or ApplicationType.Api;

    /// <summary>Grant types a type may use. Implicit, password and anything not listed are never allowed; machine-to-machine types have no user flows.</summary>
    public static IReadOnlyList<string> AllowedGrants(ApplicationType type) => type switch
    {
        ApplicationType.Web => [GrantTypes.AuthorizationCode, GrantTypes.RefreshToken, GrantTypes.ClientCredentials],
        ApplicationType.Spa or ApplicationType.Native or ApplicationType.Mobile => [GrantTypes.AuthorizationCode, GrantTypes.RefreshToken],
        ApplicationType.M2m or ApplicationType.Service => [GrantTypes.ClientCredentials],
        _ => [],
    };

    public static IReadOnlyList<string> DefaultGrants(ApplicationType type) => type switch
    {
        ApplicationType.Web or ApplicationType.Spa or ApplicationType.Native or ApplicationType.Mobile => [GrantTypes.AuthorizationCode, GrantTypes.RefreshToken],
        ApplicationType.M2m or ApplicationType.Service => [GrantTypes.ClientCredentials],
        _ => [],
    };
}

/// <summary>Redirect URI rules (FR-APP-003, AS-APP-05): exact URIs, https only except loopback, custom schemes only for native and mobile, no wildcard, fragment or userinfo.</summary>
public static class RedirectUriRules
{
    public const int MaxLength = 2048;

    private static readonly HashSet<string> BlockedSchemes = new(StringComparer.OrdinalIgnoreCase) { "javascript", "data", "file", "vbscript", "about", "blob", "ftp", "ws", "wss" };

    public static Result Validate(string? value, ApplicationType type)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength || value.Contains('*', StringComparison.Ordinal) || value.Contains('#', StringComparison.Ordinal)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return Fail();
        }

        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return string.IsNullOrEmpty(uri.Host) ? Fail() : Result.Success();
        }

        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            return uri.IsLoopback ? Result.Success() : Fail();
        }

        // Custom scheme: native and mobile only, reverse-DNS style (contains a dot), never a scheme that can run code or read files.
        var customOk = type is ApplicationType.Native or ApplicationType.Mobile && uri.Scheme.Contains('.', StringComparison.Ordinal) && !BlockedSchemes.Contains(uri.Scheme);
        return customOk ? Result.Success() : Fail();
    }

    private static Result Fail() => Result.Failure(Error.Validation("application.redirect_uri_invalid", "A redirect URI must be an exact https URL (loopback http and native custom schemes excepted), with no wildcard, fragment or credentials."));
}

/// <summary>
/// CORS origins of an application (FR-APP-003, AS-APP-06, gap G-47): exactly <c>scheme://host[:port]</c> in canonical form, as a browser sends it in <c>Origin</c>, so that matching is a plain string
/// comparison. https, or http for a loopback host only; no path (not even a slash), query, fragment, credentials or wildcard; the default port is not written.
/// </summary>
public static class OriginRules
{
    public const int MaxLength = 200;

    public static Result Validate(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength || value.Contains('*', StringComparison.Ordinal)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            || !string.Equals(value, uri.Scheme + "://" + uri.Authority, StringComparison.Ordinal))
        {
            return Result.Failure(Error.Validation("application.origin_invalid", "An origin must be scheme://host[:port] in lower case: https (http only for a loopback host), with no path, query, fragment, credentials, wildcard or default port."));
        }

        return Result.Success();
    }
}

public static class ScopeNames
{
    public static bool IsValid(string? scope) =>
        !string.IsNullOrEmpty(scope) && scope.Length <= 64 && char.IsAsciiLetterOrDigit(scope[0]) && scope.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');
}

/// <summary>A client credential. Only the keyed hash of the secret exists (HMAC-SHA-256 with a pepper, security-baseline); the plain secret is never stored.</summary>
public sealed record ClientCredential(Guid Id, byte[] SecretHash, short PepperId, CredentialState State, DateTimeOffset? ExpiresAt, DateTimeOffset CreatedAt)
{
    public bool IsUsableAt(DateTimeOffset now) =>
        State is CredentialState.Active or CredentialState.Expiring && (ExpiresAt is null || ExpiresAt > now);
}

/// <summary>The scope of the admin API (module 016). When a person signs in, only the platform's own admin sign-in client may receive it (FR-APP-008).</summary>
public static class AdminAccess
{
    public const string Scope = "admin";

    /// <summary>The client id of the admin sign-in client of the Platform Organization (FR-PLT-002). Not a secret.</summary>
    public const string SignInClientId = "synvro-admin-console";

    /// <summary>Would a token of such a client act as a person with admin access, although the platform did not provision the client for that?</summary>
    internal static bool IsReservedUse(IReadOnlyList<string> grants, IReadOnlyList<string> scopes, string? systemPurpose) =>
        systemPurpose != SystemPurposes.AdminSignIn
        && scopes.Contains(Scope, StringComparer.Ordinal)
        && (grants.Contains(GrantTypes.AuthorizationCode, StringComparer.Ordinal) || grants.Contains(GrantTypes.RefreshToken, StringComparer.Ordinal));

    internal static Error Reserved() =>
        Error.Validation("application.admin_scope_reserved", "Only the platform's admin sign-in client may receive the admin scope when a person signs in. A machine client may have it.");
}

/// <summary>The scope of the account API. It belongs to the organization's Account Portal client alone: no other may have it, to sign people in or to act for itself (FR-APP-008, AS-APP-17).</summary>
public static class AccountAccess
{
    public const string Scope = "account";

    internal static bool IsReservedUse(IReadOnlyList<string> scopes, string? systemPurpose) =>
        systemPurpose != SystemPurposes.AccountPortal && scopes.Contains(Scope, StringComparer.Ordinal);

    internal static Error Reserved() =>
        Error.Validation("application.account_scope_reserved", "Only the platform's Account Portal client may have the account scope.");
}

/// <summary>A client id an administrator chooses (FR-APP-001, AS-APP-24), for example to keep the one an application already has. The platform's own clients do not pass through here.</summary>
public static class ClientIds
{
    public const int MaxLength = 128;

    /// <summary>Kept for the platform: the admin sign-in client has a fixed id, which must stay free until it is provisioned.</summary>
    private const string PlatformPrefix = "synvro";

    /// <summary>The refusal, or null. Only the unreserved URI characters, so that the id reads the same in a URL, a form and a Basic header.</summary>
    public static Error? Check(string clientId)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        if (clientId.Length is 0 or > MaxLength || !clientId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~'))
        {
            return Error.Validation("application.client_id_invalid", "A client id has 1 to 128 letters, digits and - . _ ~ only.");
        }

        // A machine token's sub is its client id (RFC 9068 section 5): one shaped like a user id could be taken for that user by an application that reads sub.
        return clientId.StartsWith(PlatformPrefix, StringComparison.OrdinalIgnoreCase) || Guid.TryParse(clientId, out _)
            ? Error.Validation("application.client_id_reserved", "This client id is reserved: it may not start with 'synvro' or have the form of a UUID.")
            : null;
    }
}

/// <summary>Why the platform itself owns a client. A client with a purpose is managed by the platform, not by the organization's administrators.</summary>
public static class SystemPurposes
{
    /// <summary>The confidential client of the organization's Account Portal (FR-RLM-002, ADR-007).</summary>
    public const string AccountPortal = "account-portal";

    /// <summary>The client through which people sign in to the admin API (FR-APP-008, FR-PLT-002).</summary>
    public const string AdminSignIn = "admin-sign-in";
}

/// <summary>When the person is asked for consent (FR-CNS-002).</summary>
public static class ConsentModes
{
    public const string Implicit = "implicit";
    public const string Required = "required";
    public const string EveryTime = "explicit-every-time";

    public static string Default(bool firstParty) => firstParty ? Implicit : Required;

    /// <summary><c>implicit</c> is for first-party applications only.</summary>
    public static bool IsValid(string mode, bool firstParty) => mode is Required or EveryTime || (mode == Implicit && firstParty);

    public static Error Invalid() => Error.Validation("application.consent_mode_invalid", "The consent mode is implicit (first-party applications only), required or explicit-every-time.");
}

/// <summary>An OAuth client of one organization (FR-APP-001..003).</summary>
public sealed class OAuthApplication
{
    public const int MaxOverlapHours = 168;

    private readonly List<ClientCredential> _credentials;
    private bool _mfaRequired;
    private readonly List<ClientKey> _keys = [];

    private OAuthApplication(Guid id, Guid organizationId, string clientId, string name, ApplicationType type, ApplicationStatus status, IReadOnlyList<string> grants, IReadOnlyList<string> redirectUris, IReadOnlyList<string> scopes, IEnumerable<ClientCredential> credentials, int rowVersion, bool firstParty, IReadOnlyList<string> postLogoutUris, string? backchannelLogoutUri = null, bool backchannelLogoutSessionRequired = false, bool mfaRequired = false, IReadOnlyList<string>? allowedOrigins = null)
    {
        Id = id;
        OrganizationId = organizationId;
        ClientId = clientId;
        Name = name;
        Type = type;
        Status = status;
        GrantTypes = grants;
        RedirectUris = redirectUris;
        PostLogoutUris = postLogoutUris;
        AllowedOrigins = allowedOrigins ?? [];
        BackchannelLogoutUri = backchannelLogoutUri;
        BackchannelLogoutSessionRequired = backchannelLogoutSessionRequired;
        _mfaRequired = mfaRequired;
        AllowedScopes = scopes;
        _credentials = [.. credentials];
        RowVersion = rowVersion;
        FirstParty = firstParty;
        ConsentMode = ConsentModes.Default(firstParty);
    }

    public Guid Id { get; }

    public Guid OrganizationId { get; }

    public string ClientId { get; }

    public string Name { get; private set; }

    public ApplicationType Type { get; }

    public ApplicationStatus Status { get; private set; }

    public IReadOnlyList<string> GrantTypes { get; private set; }

    public IReadOnlyList<string> RedirectUris { get; private set; }

    /// <summary>Where the end-session endpoint may send the user back (RP-initiated logout); exact match, same rules as redirect URIs.</summary>
    public IReadOnlyList<string> PostLogoutUris { get; private set; }

    /// <summary>The origins of browser applications that may call this organization's endpoints (CORS, exact match, no wildcard; see <see cref="OriginRules"/>).</summary>
    public IReadOnlyList<string> AllowedOrigins { get; private set; }

    /// <summary>Where the OP posts a logout token when an SSO session of this application ends (OIDC Back-Channel Logout 1.0); null = the application is not notified. https, or loopback http.</summary>
    public string? BackchannelLogoutUri { get; private set; }

    /// <summary>Whether the application needs the <c>sid</c> claim in the logout token. Synvro always includes <c>sid</c>; the flag is kept for the registration metadata.</summary>
    public bool BackchannelLogoutSessionRequired { get; private set; }

    /// <summary>Everyone who signs in to this application needs a second factor (FR-MFA-004). A session that did not pass one is sent back to the login; a user without an authenticator enrols there.</summary>
    public bool MfaRequired => _mfaRequired || SystemPurpose == SystemPurposes.AdminSignIn;

    public IReadOnlyList<string> AllowedScopes { get; private set; }

    public IReadOnlyList<ClientCredential> Credentials => _credentials;

    public const int MaxUsableKeys = 5;

    /// <summary>Public keys for <c>private_key_jwt</c> (FR-APP-002); beside, not instead of, any secret.</summary>
    public IReadOnlyList<ClientKey> Keys => _keys;

    /// <summary>Registers a public key. Only an application that may hold a secret may hold a key; at most <see cref="MaxUsableKeys"/> are usable at once.</summary>
    public Result<ClientKey> AddKey(string? jwk, DateTimeOffset now)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure<ClientKey>(SystemManaged());
        }

        if (!ApplicationTypes.AllowsSecret(Type))
        {
            return Result.Failure<ClientKey>(Error.Validation("application.key_not_allowed", "An application of this type cannot keep a private key, so it has no client authentication."));
        }

        if (ClientKeyRules.Normalize(jwk) is var normalized && normalized.IsFailure)
        {
            return Result.Failure<ClientKey>(normalized.Error);
        }

        if (_keys.Count(k => k.IsUsableAt(now)) >= MaxUsableKeys)
        {
            return Result.Failure<ClientKey>(Error.Conflict("application.too_many_keys", "Revoke a key before adding another."));
        }

        var key = new ClientKey(Guid.CreateVersion7(), normalized.Value, CredentialState.Active, null, now);
        _keys.Add(key);
        return Result.Success(key);
    }

    public int RowVersion { get; }

    /// <summary>
    /// Set once, by provisioning (see <see cref="SystemPurposes"/>). The secret of such a client lives only in the vault and its sign-in addresses are fixed by the platform, so nothing that
    /// issues or ends a secret, or changes URIs, grants, scopes, name or consent, is allowed. Deactivation and requiring MFA stay possible: both only restrict access. Ending the requirement does not, so the admin
    /// sign-in client always requires a second factor, whatever is stored (FR-APP-008: MFA is mandatory for all admin roles).
    /// </summary>
    public string? SystemPurpose { get; private set; }

    /// <summary>The organization's own application. It may be given the <c>implicit</c> consent mode.</summary>
    public bool FirstParty { get; private set; }

    public string ConsentMode { get; private set; }

    public static Result<OAuthApplication> Create(Guid organizationId, string clientId, string? name, ApplicationType type, IReadOnlyList<string>? grants, IReadOnlyList<string>? redirectUris, IReadOnlyList<string>? scopes, bool firstParty = false, IReadOnlyList<string>? postLogoutUris = null, string? systemPurpose = null, string? consentMode = null)
    {
        if (consentMode is not null && !ConsentModes.IsValid(consentMode, firstParty))
        {
            return Result.Failure<OAuthApplication>(ConsentModes.Invalid());
        }

        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 100)
        {
            return Result.Failure<OAuthApplication>(Error.Validation("application.name_invalid", "A name of 1 to 100 characters is required."));
        }

        var grantList = (grants is { Count: > 0 } ? grants : ApplicationTypes.DefaultGrants(type)).Distinct(StringComparer.Ordinal).ToList();
        var allowed = ApplicationTypes.AllowedGrants(type);
        if (grantList.Any(g => !allowed.Contains(g)))
        {
            return Result.Failure<OAuthApplication>(Error.Validation("application.grant_not_allowed", "A grant type is not allowed for this application type."));
        }

        var uris = (redirectUris ?? []).Distinct(StringComparer.Ordinal).ToList();
        foreach (var uri in uris)
        {
            var valid = RedirectUriRules.Validate(uri, type);
            if (valid.IsFailure)
            {
                return Result.Failure<OAuthApplication>(valid.Error);
            }
        }

        var logoutUris = (postLogoutUris ?? []).Distinct(StringComparer.Ordinal).ToList();
        foreach (var uri in logoutUris)
        {
            var valid = RedirectUriRules.Validate(uri, type);
            if (valid.IsFailure)
            {
                return Result.Failure<OAuthApplication>(valid.Error);
            }
        }

        if (grantList.Contains(Domain.GrantTypes.AuthorizationCode) && uris.Count == 0)
        {
            return Result.Failure<OAuthApplication>(Error.Validation("application.redirect_uri_required", "An application using the authorization code flow needs at least one redirect URI."));
        }

        var scopeList = (scopes ?? []).Distinct(StringComparer.Ordinal).ToList();
        if (scopeList.Any(s => !ScopeNames.IsValid(s)))
        {
            return Result.Failure<OAuthApplication>(Error.Validation("application.scope_invalid", "Scope names are letters, digits and . _ : - only; wildcards are not allowed."));
        }

        if (AdminAccess.IsReservedUse(grantList, scopeList, systemPurpose))
        {
            return Result.Failure<OAuthApplication>(AdminAccess.Reserved());
        }

        if (AccountAccess.IsReservedUse(scopeList, systemPurpose))
        {
            return Result.Failure<OAuthApplication>(AccountAccess.Reserved());
        }

        return Result.Success(new OAuthApplication(Guid.CreateVersion7(), organizationId, clientId, trimmed, type, ApplicationStatus.Active, grantList, uris, scopeList, [], 1, firstParty, logoutUris) { SystemPurpose = systemPurpose, ConsentMode = consentMode ?? ConsentModes.Default(firstParty) });
    }

    /// <summary>Marks a new client as managed by the platform. Only provisioning calls this, before the client is first stored.</summary>
    public void MarkSystemManaged(string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        SystemPurpose = SystemPurpose is null ? purpose : throw new InvalidOperationException("the purpose of a system client is set once");
    }

    private static Error SystemManaged() =>
        Error.Conflict("application.system_managed", "The platform manages this application; its secret, addresses and permissions cannot be changed here. It can be deactivated.");

    /// <summary>Whether authorization requests must carry a PKCE challenge (FR-APP-010, AB-05). Only a confidential web application of the organization can switch it off.</summary>
    public bool RequirePkce { get; private set; } = true;

    /// <summary>The algorithm that signs this application's ID and logout tokens: <c>ES256</c> or <c>RS256</c>.</summary>
    public string IdTokenSigningAlg { get; private set; } = DefaultSigningAlg;

    public const string DefaultSigningAlg = "ES256";

    /// <summary>Sets the two choices of FR-APP-010; a null argument leaves that one as it is, and nothing changes on failure.</summary>
    public Result Choose(bool? requirePkce, string? idTokenSigningAlg)
    {
        if (requirePkce is null && idTokenSigningAlg is null)
        {
            return Result.Success();
        }

        if (SystemPurpose is not null)
        {
            return Result.Failure(SystemManaged());
        }

        if (idTokenSigningAlg is not (null or DefaultSigningAlg or "RS256"))
        {
            return Result.Failure(Error.Validation("application.signing_alg_invalid", "The ID token signing algorithm is ES256 or RS256."));
        }

        if (requirePkce == false && Type != ApplicationType.Web)
        {
            return Result.Failure(Error.Validation("application.pkce_required", "Only a confidential web application may switch PKCE off."));
        }

        RequirePkce = requirePkce ?? RequirePkce;
        IdTokenSigningAlg = idTokenSigningAlg ?? IdTokenSigningAlg;
        return Result.Success();
    }

    public const int MaxJwksUriLength = 2000;

    /// <summary>Where the client publishes the public keys it signs its assertions with (FR-APP-002); used beside any registered key.</summary>
    public string? JwksUri { get; private set; }

    /// <summary>Sets or, with null, removes the key set address. That it can be fetched is checked by the command (AS-APP-04).</summary>
    public Result SetJwksUri(string? uri)
    {
        if (Status == ApplicationStatus.Deleted)
        {
            return Result.Failure(Error.NotFound("application.not_found", "No such application."));
        }

        if (SystemPurpose is not null)
        {
            return Result.Failure(SystemManaged());
        }

        if (!ApplicationTypes.AllowsSecret(Type))
        {
            return Result.Failure(Error.Validation("application.key_not_allowed", "An application of this type cannot keep a private key, so it has no client authentication."));
        }

        if (uri is not null
            && (uri.Length > MaxJwksUriLength || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length > 0 || parsed.Fragment.Length > 0))
        {
            return Result.Failure(Error.Validation("application.jwks_uri_invalid", "The key set address is an https URL without user information or fragment."));
        }

        JwksUri = uri;
        return Result.Success();
    }

    /// <summary>The application's own token lifetimes (FR-OID-005, FR-APP-004); empty: the organization's.</summary>
    public TokenLifetimes Lifetimes { get; private set; } = TokenLifetimes.None;

    /// <summary>Replaces the application's lifetimes; none may be longer than the platform's, or than the organization's where it chose one.</summary>
    public Result SetLifetimes(TokenLifetimes chosen, TokenLifetimes organizationCeiling)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(organizationCeiling);
        if (Status == ApplicationStatus.Deleted)
        {
            return Result.Failure(Error.NotFound("application.not_found", "No such application."));
        }

        if (!chosen.IsWithinPlatformBounds)
        {
            return Result.Failure(Error.Validation("application.token_lifetime_invalid", "Access and ID tokens live 1 to 10 minutes, refresh tokens 60 to 43200 minutes."));
        }

        if (!chosen.IsWithin(organizationCeiling))
        {
            return Result.Failure(Error.Validation("application.token_lifetime_above_organization", "An application's tokens cannot live longer than the organization allows."));
        }

        Lifetimes = chosen;
        return Result.Success();
    }

    public static OAuthApplication Rehydrate(Guid id, Guid organizationId, string clientId, string name, ApplicationType type, ApplicationStatus status, IReadOnlyList<string> grants, IReadOnlyList<string> redirectUris, IReadOnlyList<string> scopes, IEnumerable<ClientCredential> credentials, int rowVersion, bool firstParty, IReadOnlyList<string>? postLogoutUris = null, string? backchannelLogoutUri = null, bool backchannelLogoutSessionRequired = false, bool mfaRequired = false, string? systemPurpose = null, string? consentMode = null, IReadOnlyList<string>? allowedOrigins = null, bool assignmentRequired = false, bool requirePkce = true, string idTokenSigningAlg = DefaultSigningAlg, TokenLifetimes? lifetimes = null, IEnumerable<ClientKey>? keys = null, string? jwksUri = null)
    {
        var application =
        new OAuthApplication(id, organizationId, clientId, name, type, status, grants, redirectUris, scopes, credentials, rowVersion, firstParty, postLogoutUris ?? [], backchannelLogoutUri, backchannelLogoutSessionRequired, mfaRequired, allowedOrigins) { SystemPurpose = systemPurpose, ConsentMode = consentMode ?? ConsentModes.Default(firstParty), AssignmentRequired = assignmentRequired, RequirePkce = requirePkce, IdTokenSigningAlg = idTokenSigningAlg, Lifetimes = lifetimes ?? TokenLifetimes.None, JwksUri = jwksUri };
        application._keys.AddRange(keys ?? []);
        return application;
    }

    /// <summary>FR-APP-001: change the name, grant types, allowed scopes or first-party flag. A null argument leaves that field unchanged; the result is validated as a whole, so nothing changes on failure.</summary>
    public Result Update(string? name, IReadOnlyList<string>? grants, IReadOnlyList<string>? scopes, bool? firstParty, string? consentMode = null)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure(SystemManaged());
        }

        var newName = name is null ? Name : name.Trim();
        if (string.IsNullOrEmpty(newName) || newName.Length > 100)
        {
            return Result.Failure(Error.Validation("application.name_invalid", "A name of 1 to 100 characters is required."));
        }

        var newGrants = grants is null ? GrantTypes : [.. grants.Distinct(StringComparer.Ordinal)];
        var allowed = ApplicationTypes.AllowedGrants(Type);
        if (newGrants.Count == 0 || newGrants.Any(g => !allowed.Contains(g)))
        {
            return Result.Failure(Error.Validation("application.grant_not_allowed", "A grant type is not allowed for this application type."));
        }

        if (newGrants.Contains(Domain.GrantTypes.AuthorizationCode) && RedirectUris.Count == 0)
        {
            return Result.Failure(Error.Validation("application.redirect_uri_required", "An application using the authorization code flow needs at least one redirect URI."));
        }

        var newScopes = scopes is null ? AllowedScopes : [.. scopes.Distinct(StringComparer.Ordinal)];
        if (newScopes.Any(s => !ScopeNames.IsValid(s)))
        {
            return Result.Failure(Error.Validation("application.scope_invalid", "Scope names are letters, digits and . _ : - only; wildcards are not allowed."));
        }

        if (AdminAccess.IsReservedUse(newGrants, newScopes, SystemPurpose))
        {
            return Result.Failure(AdminAccess.Reserved());
        }

        if (AccountAccess.IsReservedUse(newScopes, SystemPurpose))
        {
            return Result.Failure(AccountAccess.Reserved());
        }

        // A change of the first-party flag moves a default mode with it; "ask every time" is kept.
        var newFirstParty = firstParty ?? FirstParty;
        var newMode = consentMode ?? (newFirstParty == FirstParty || ConsentMode == ConsentModes.EveryTime ? ConsentMode : ConsentModes.Default(newFirstParty));
        if (!ConsentModes.IsValid(newMode, newFirstParty))
        {
            return Result.Failure(ConsentModes.Invalid());
        }

        ConsentMode = newMode;
        Name = newName;
        GrantTypes = newGrants;
        AllowedScopes = newScopes;
        FirstParty = firstParty ?? FirstParty;
        return Result.Success();
    }

    public void AddCredential(ClientCredential credential) => _credentials.Add(credential);

    /// <summary>Adds the new credential; existing active ones keep working for <paramref name="overlap"/> (Expiring) or stop at once (Revoked) when it is zero. Returns when the old secrets stop working.</summary>
    public Result<DateTimeOffset?> RotateSecret(ClientCredential next, TimeSpan overlap, DateTimeOffset now)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure<DateTimeOffset?>(SystemManaged());
        }

        if (!ApplicationTypes.AllowsSecret(Type))
        {
            return Result.Failure<DateTimeOffset?>(Error.Validation("application.secret_not_allowed", "This application type cannot have a client secret."));
        }

        if (overlap < TimeSpan.Zero || overlap > TimeSpan.FromHours(MaxOverlapHours))
        {
            return Result.Failure<DateTimeOffset?>(Error.Validation("application.overlap_invalid", $"The overlap is 0 to {MaxOverlapHours} hours."));
        }

        return Replace(next, overlap, now);
    }

    private Result<DateTimeOffset?> Replace(ClientCredential next, TimeSpan overlap, DateTimeOffset now)
    {
        DateTimeOffset? until = overlap == TimeSpan.Zero ? null : now + overlap;
        for (var i = 0; i < _credentials.Count; i++)
        {
            var state = _credentials[i].State;
            if (until is null && state is CredentialState.Active or CredentialState.Expiring)
            {
                // Rotation without overlap is a hard cut: every older secret stops working, including ones still inside an earlier overlap window.
                _credentials[i] = _credentials[i] with { State = CredentialState.Revoked };
            }
            else if (until is not null && state == CredentialState.Active)
            {
                _credentials[i] = _credentials[i] with { State = CredentialState.Expiring, ExpiresAt = until };
            }
        }

        _credentials.Add(next);
        return Result.Success(until);
    }

    /// <summary>
    /// FR-APP-009: the platform's own replacement of the secret of a client it provisioned. The older secrets keep working for <paramref name="overlap"/>, or stop at once when it is zero.
    /// An application's administrator cannot do this: <see cref="RotateSecret"/> refuses such a client.
    /// </summary>
    public Result<DateTimeOffset?> RotateSystemSecret(ClientCredential next, TimeSpan overlap, DateTimeOffset now)
    {
        if (SystemPurpose is null || !ApplicationTypes.AllowsSecret(Type))
        {
            return Result.Failure<DateTimeOffset?>(Error.Conflict("application.secret_not_allowed", "This client has no secret the platform manages."));
        }

        return overlap < TimeSpan.Zero || overlap > TimeSpan.FromHours(MaxSystemOverlapHours)
            ? Result.Failure<DateTimeOffset?>(Error.Validation("application.overlap_invalid", $"The overlap is 0 to {MaxSystemOverlapHours} hours."))
            : Replace(next, overlap, now);
    }

    public const int MaxSystemOverlapHours = 24;

    /// <summary>
    /// Adds <paramref name="next"/> and ends the named credential after <paramref name="overlap"/> (at once when zero); other credentials are untouched. Unknown id:
    /// <c>application.credential_not_found</c>; a revoked or lapsed credential cannot be rotated (conflict). Returns when the named secret stops working.
    /// </summary>
    public Result<DateTimeOffset?> RotateCredential(Guid credentialId, ClientCredential next, TimeSpan overlap, DateTimeOffset now)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure<DateTimeOffset?>(SystemManaged());
        }

        if (!ApplicationTypes.AllowsSecret(Type))
        {
            return Result.Failure<DateTimeOffset?>(Error.Validation("application.secret_not_allowed", "This application type cannot have a client secret."));
        }

        if (overlap < TimeSpan.Zero || overlap > TimeSpan.FromHours(MaxOverlapHours))
        {
            return Result.Failure<DateTimeOffset?>(Error.Validation("application.overlap_invalid", $"The overlap is 0 to {MaxOverlapHours} hours."));
        }

        var i = _credentials.FindIndex(c => c.Id == credentialId);
        if (i < 0)
        {
            return Result.Failure<DateTimeOffset?>(Error.NotFound("application.credential_not_found", "No such credential."));
        }

        if (!_credentials[i].IsUsableAt(now))
        {
            return Result.Failure<DateTimeOffset?>(Error.Conflict("application.credential_revoked", "The credential is revoked or has expired."));
        }

        DateTimeOffset? until = overlap == TimeSpan.Zero ? null : now + overlap;
        _credentials[i] = until is null
            ? _credentials[i] with { State = CredentialState.Revoked }
            : _credentials[i] with { State = CredentialState.Expiring, ExpiresAt = _credentials[i].ExpiresAt is { } e && e < until ? e : until };
        _credentials.Add(next);
        return Result.Success(until);
    }

    /// <summary>Ends one credential at once. Unknown id: <c>application.credential_not_found</c>; already revoked: a conflict. Tokens already issued are not touched.</summary>
    public Result RevokeCredential(Guid credentialId)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure(SystemManaged());
        }

        var i = _credentials.FindIndex(c => c.Id == credentialId);
        if (i < 0 && _keys.FindIndex(k => k.Id == credentialId) is var j and >= 0)
        {
            if (_keys[j].State == CredentialState.Revoked)
            {
                return Result.Failure(Error.Conflict("application.credential_revoked", "The credential is already revoked."));
            }

            _keys[j] = _keys[j] with { State = CredentialState.Revoked };
            return Result.Success();
        }

        if (i < 0)
        {
            return Result.Failure(Error.NotFound("application.credential_not_found", "No such credential."));
        }

        if (_credentials[i].State == CredentialState.Revoked)
        {
            return Result.Failure(Error.Conflict("application.credential_revoked", "The credential is already revoked."));
        }

        _credentials[i] = _credentials[i] with { State = CredentialState.Revoked };
        return Result.Success();
    }

    /// <summary>Replaces the redirect URIs (exact, https or loopback for native, no wildcards). An application using the authorization code flow keeps at least one.</summary>
    public Result ReplaceRedirectUris(IReadOnlyList<string>? values)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure(SystemManaged());
        }

        var uris = (values ?? []).Distinct(StringComparer.Ordinal).ToList();
        if (Validate(uris) is { IsFailure: true } invalid)
        {
            return invalid;
        }

        if (uris.Count == 0 && GrantTypes.Contains(Domain.GrantTypes.AuthorizationCode))
        {
            return Result.Failure(Error.Validation("application.redirect_uri_required", "An application using the authorization code flow needs at least one redirect URI."));
        }

        RedirectUris = uris;
        return Result.Success();
    }

    /// <summary>Replaces the post-logout redirect URIs (same rules; may be empty).</summary>
    public Result ReplacePostLogoutUris(IReadOnlyList<string>? values)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure(SystemManaged());
        }

        var uris = (values ?? []).Distinct(StringComparer.Ordinal).ToList();
        if (Validate(uris) is { IsFailure: true } invalid)
        {
            return invalid;
        }

        PostLogoutUris = uris;
        return Result.Success();
    }

    /// <summary>Replaces the CORS origins (may be empty). The list is checked as a whole; nothing changes on failure.</summary>
    public Result ReplaceAllowedOrigins(IReadOnlyList<string>? values)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure(SystemManaged());
        }

        var origins = (values ?? []).Distinct(StringComparer.Ordinal).ToList();
        foreach (var origin in origins)
        {
            if (OriginRules.Validate(origin) is { IsFailure: true } invalid)
            {
                return invalid;
            }
        }

        AllowedOrigins = origins;
        return Result.Success();
    }

    /// <summary>Only people assigned to the application may sign in to it (FR-APP-004).</summary>
    public bool AssignmentRequired { get; private set; }

    /// <summary>Not for the platform's own sign-in clients: requiring an assignment there would shut administrators out.</summary>
    public Result SetAssignmentRequired(bool required)
    {
        if (required && SystemPurpose is not null)
        {
            return Result.Failure(Error.Conflict("application.system_managed", "This application is managed by the system."));
        }

        AssignmentRequired = required;
        return Result.Success();
    }

    public Result SetMfaRequired(bool required)
    {
        if (!required && SystemPurpose == SystemPurposes.AdminSignIn)
        {
            return Result.Failure(Error.Conflict("application.system_managed", "Signing in to administer always needs a second factor."));
        }

        _mfaRequired = required;
        return Result.Success();
    }

    /// <summary>Sets or clears (null) the back-channel logout endpoint. The URI is absolute, https (http only on loopback), has no fragment, wildcard or credentials; custom schemes make no sense for a server-to-server call.</summary>
    public Result SetBackchannelLogout(string? uri, bool sessionRequired)
    {
        if (SystemPurpose is not null)
        {
            return Result.Failure(SystemManaged());
        }

        if (uri is null)
        {
            BackchannelLogoutUri = null;
            BackchannelLogoutSessionRequired = false;
            return Result.Success();
        }

        if (RedirectUriRules.Validate(uri, Type).IsFailure || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
        {
            return Result.Failure(Error.Validation("application.backchannel_logout_uri_invalid", "The back-channel logout URI must be an exact https URL (loopback http excepted), with no wildcard, fragment or credentials."));
        }

        BackchannelLogoutUri = uri;
        BackchannelLogoutSessionRequired = sessionRequired;
        return Result.Success();
    }

    private Result Validate(List<string> uris)
    {
        foreach (var uri in uris)
        {
            var valid = RedirectUriRules.Validate(uri, Type);
            if (valid.IsFailure)
            {
                return valid;
            }
        }

        return Result.Success();
    }

    public void Disable() => Status = ApplicationStatus.Disabled;

    public void Activate() => Status = ApplicationStatus.Active;

    /// <summary>Only a disabled application is deleted (owner decision 2026-12-28); every secret is revoked with it.</summary>
    public Result Delete()
    {
        if (Status == ApplicationStatus.Active)
        {
            return Result.Failure(Error.Conflict("application.active", "Deactivate the application before deleting it."));
        }

        foreach (var id in Credentials.Where(c => c.State != CredentialState.Revoked).Select(c => c.Id).ToList())
        {
            var revoked = RevokeCredential(id);
            if (revoked.IsFailure)
            {
                return Result.Failure(revoked.Error);
            }
        }

        Status = ApplicationStatus.Deleted;
        return Result.Success();
    }
}
