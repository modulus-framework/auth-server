namespace Synvro.Modules.Applications.Contracts;

public static class ApplicationEventTypes
{
    public const string ApplicationCreated = "application.created";
    public const string ApplicationUpdated = "application.updated";
    public const string ClientSecretRotated = "application.secret_rotated";
    public const string ClientSecretRevoked = "application.secret_revoked";
}

/// <summary>Event data carries ids and the type or status only; never a secret, hash or redirect list (Constitution IV).</summary>
public sealed record ApplicationCreated(Guid ApplicationId, string ClientId, string Type);

public sealed record ApplicationUpdated(Guid ApplicationId, string Status, IReadOnlyList<string>? Fields = null);

/// <summary>The back-channel logout registration of an application (<c>uri</c> null = not notified).</summary>
public sealed record BackchannelLogoutDto(string? Uri, bool SessionRequired);

/// <summary>Whether the application requires a second factor of everyone who signs in to it.</summary>
public sealed record MfaPolicyDto(bool Required);

/// <summary>The key set address of an application; null: none.</summary>
public sealed record ClientJwksUriDto(string? JwksUri);

/// <summary>Token lifetimes of an application in minutes (<c>TokenLifetimes</c>); absent: inherited.</summary>
public sealed record TokenLifetimesDto(int? AccessTokenMinutes = null, int? IdTokenMinutes = null, int? RefreshTokenMinutes = null);

/// <summary>Whether only assigned people may sign in (FR-APP-004).</summary>
public sealed record AssignmentPolicyDto(bool Required);

/// <summary>A list of URIs as the admin API shows it (<c>UriList</c>).</summary>
public sealed record UriListDto(IReadOnlyList<string> Values);

public sealed record ClientSecretRotated(Guid ApplicationId, Guid CredentialId);

public sealed record ClientSecretRevoked(Guid ApplicationId, Guid CredentialId);

public static class CredentialKinds
{
    public const string Secret = "secret";

    public const string PrivateKeyJwt = "private_key_jwt";
}

/// <summary>A credential as the admin API lists it: state and dates only, never the secret or its hash. A credential past its expiry shows as Expired.</summary>
public sealed record CredentialInfoDto(Guid Id, string Kind, string State, DateTimeOffset? ExpiresAt, DateTimeOffset CreatedAt);

public sealed record ApplicationDto(Guid Id, string ClientId, string Name, string Type, string Status, IReadOnlyList<string> GrantTypes, IReadOnlyList<string> RedirectUris, IReadOnlyList<string> AllowedScopes, bool FirstParty = false, string? BackchannelLogoutUri = null, bool MfaRequired = false, [property: System.Text.Json.Serialization.JsonIgnore] int RowVersion = 0)
{
    /// <summary>implicit, required or explicit-every-time (FR-CNS-002).</summary>
    public string ConsentMode { get; init; } = "required";

    public IReadOnlyList<string> PostLogoutUris { get; init; } = [];

    /// <summary>FR-APP-010: authorization requests must carry a PKCE challenge.</summary>
    public bool RequirePkce { get; init; } = true;

    /// <summary>FR-APP-010: <c>ES256</c> or <c>RS256</c>, for ID and logout tokens.</summary>
    public string IdTokenSigningAlg { get; init; } = "ES256";

    /// <summary>The CORS origins of the application (FR-APP-003).</summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    public bool BackchannelLogoutSessionRequired { get; init; }

    /// <summary>Only members of the groups assigned to the application may use it (FR-APP-004).</summary>
    public bool AssignmentRequired { get; init; }

    /// <summary>Where the client publishes its public keys (<c>private_key_jwt</c>, FR-APP-002).</summary>
    public string? JwksUri { get; init; }

    /// <summary>The application's own token lifetimes in minutes (FR-OID-005); an absent one is the organization's.</summary>
    public TokenLifetimesDto TokenLifetimes { get; init; } = new();
}

public sealed record ApplicationPage(IReadOnlyList<ApplicationDto> Items, string? NextCursor);

/// <summary>The secret is returned here once and never again (AS-APP-02).</summary>
public sealed record CreatedApplicationDto(ApplicationDto Application, string? ClientSecret);

public sealed record RotatedSecretDto(Guid ApplicationId, string ClientSecret, DateTimeOffset? PreviousExpiresAt, Guid CredentialId = default);

/// <summary>A client the platform provisioned. It carries no secret.</summary>
public sealed record ProvisionedClient(Guid ApplicationId, string ClientId);

/// <summary>
/// How the admin sign-in clients are made. <c>Confidential</c> is set when this installation serves the Identity Console (AS-PLT-21): the client then has a secret, kept in the vault where
/// only the web host's role can read it. Otherwise the Platform Organization's client is public. <c>ConsoleAddress</c> is the address the Console is served at.
/// </summary>
public sealed record AdminSignInOptions(bool Confidential, Uri? ConsoleAddress = null)
{
    /// <summary>Where the secret of the Platform Organization's client is.</summary>
    public const string SecretPath = "platform/console-client";

    public const string SecretKey = "client_secret";

    public static string TenantSecretPath(Guid organizationId) => $"organizations/{organizationId:D}/console-client";

    /// <summary>
    /// The one redirect address of a tenant's client: <c>/bff/callback</c> on its registered hostname, with the Console's port. Null when tenants get no such client: no Console, or one
    /// served over http (FR-APP-008, AS-APP-16).
    /// </summary>
    public string? TenantRedirectUri(string hostname) =>
        Confidential && ConsoleAddress is { Scheme: "https" } console ? new UriBuilder("https", hostname, console.Port, "/bff/callback").Uri.AbsoluteUri : null;
}

/// <summary>
/// Where the Account Portal is served (<c>AccountPortal:PublicOrigin</c>): the redirect address of an organization's portal client is <c>/account/callback</c> on its registered hostname with this
/// origin's port, which is the address the portal's backend sends the browser back to. Without it the address has no port, as when the portal is served on 443.
/// </summary>
public sealed record AccountPortalOptions(Uri PublicOrigin)
{
    public string RedirectUri(string hostname) => new UriBuilder("https", hostname, PublicOrigin.Port, "/account/callback").Uri.AbsoluteUri;
}

/// <summary>
/// The admin sign-in client of an organization (FR-PLT-002, FR-APP-008): authorization code with PKCE (public, or confidential with the Console: <see cref="AdminSignInOptions"/>), the only client through which a person may receive the admin scope.
/// Found by its stored purpose, so a repeat is safe. Not an HTTP operation and not a command: only platform provisioning may call it.
/// </summary>
public interface IAdminSignInClientPort
{
    /// <summary>True when there is at least one address and every one is an exact https URL, or http on loopback.</summary>
    bool AcceptsRedirectUris(IReadOnlyList<string> redirectUris);

    /// <summary>The Platform Organization's client, made at first-run setup.</summary>
    Task<ProvisionedClient> EnsureAsync(Guid organizationId, IReadOnlyList<string> redirectUris, CancellationToken cancellationToken);

    /// <summary>Any other organization's client: always confidential, with its secret at <see cref="AdminSignInOptions.TenantSecretPath"/>.</summary>
    Task<ProvisionedClient> EnsureForTenantAsync(Guid organizationId, string redirectUri, CancellationToken cancellationToken);
}


/// <summary>
/// Creates an organization's first-party Account Portal client (a confidential <c>web</c> client, authorization code with PKCE, found by name so a repeat is safe). The secret is handed to
/// <c>storeSecret</c> before the client is committed: if storing fails nothing is created, and it is never returned. Not an HTTP operation and not a command.
/// </summary>
public interface IPortalClientPort
{
    Task<ProvisionedClient> EnsurePortalClientAsync(Guid organizationId, string name, IReadOnlyList<string> redirectUris, Func<string, string, CancellationToken, Task> storeSecret, CancellationToken cancellationToken);
}

/// <summary>A resource (audience) as the admin API shows it (<c>Resource</c>, contract 008 draft.6). <c>Sensitive</c> is always false until reference tokens exist.</summary>
public sealed record ResourceDto(Guid Id, string Identifier, string Name, IReadOnlyList<string> Scopes, bool Sensitive, string? IntrospectionClientId, [property: System.Text.Json.Serialization.JsonIgnore] int RowVersion = 0);

public sealed record ResourcePage(IReadOnlyList<ResourceDto> Items, string? NextCursor);

/// <summary>A scope as the admin API shows it (<c>Scope</c>, contract 008). A built-in scope has no id and cannot be changed.</summary>
public sealed record ScopeDto(Guid? Id, string Name, string? DisplayName, string? Description, bool BuiltIn, bool ConsentRequired = false, [property: System.Text.Json.Serialization.JsonIgnore] int RowVersion = 0)
{
    public IReadOnlyList<ScopeClaimDto> Claims { get; init; } = [];

    /// <summary>A person is granted the scope only while holding one of these permissions.</summary>
    public IReadOnlyList<string> RequiredPermissions { get; init; } = [];
}

/// <summary>A claim a scope adds to tokens: <c>attribute</c> names a user attribute, <c>constant</c> carries a text, number or boolean.</summary>
public sealed record ScopeClaimDto(string? Claim, string? Kind, string? Attribute = null, System.Text.Json.JsonElement? Value = null);

public sealed record ScopePage(IReadOnlyList<ScopeDto> Items, string? NextCursor);

public sealed record DeletedScopeDto(string Name);

/// <summary>The texts an organization gave a scope, for the consent screen (FR-CNS-001).</summary>
public sealed record ScopeText(string? DisplayName, string? Description, bool ConsentRequired = false);

public interface IScopeDescriptions
{
    /// <summary>The registered ones among <paramref name="names"/>.</summary>
    Task<IReadOnlyDictionary<string, ScopeText>> ForAsync(Guid organizationId, IReadOnlyCollection<string> names, CancellationToken cancellationToken);
}

/// <summary>The answer of a deletion: which resource is gone.</summary>
public sealed record DeletedResourceDto(Guid Id);
