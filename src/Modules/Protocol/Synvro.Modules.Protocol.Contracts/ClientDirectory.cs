namespace Synvro.Modules.Protocol.Contracts;

/// <summary>An authenticated OAuth client of one organization and the scopes it may request.</summary>
public sealed record ProtocolClient(string ClientId, IReadOnlySet<string> AllowedScopes, Guid? ApplicationId = null);

/// <summary>
/// A registered, active application as the protocol layer sees it (FR-APP-001/003). <c>MayActAsAdministrator</c> is true only for the platform's admin sign-in client: no other client may
/// receive the <c>admin</c> scope when a person signs in (FR-APP-008). <c>IsAccountPortal</c> is true only for the Account Portal client: no other receives the <c>account</c> scope. Both are
/// false unless the directory says otherwise.
/// </summary>
public sealed record ProtocolApplication(
    string ClientId,
    bool IsConfidential,
    bool FirstParty,
    IReadOnlyList<string> RedirectUris,
    IReadOnlySet<string> AllowedScopes,
    IReadOnlySet<string> GrantTypes,
    IReadOnlyList<string>? PostLogoutUris = null,
    string? BackchannelLogoutUri = null,
    bool MfaRequired = false,
    bool MayActAsAdministrator = false,
    Guid? ApplicationId = null,
    bool IsAccountPortal = false,
    string ConsentMode = "required",
    bool AssignmentRequired = false,
    bool RequirePkce = true,
    string IdTokenSigningAlg = "ES256",
    Synvro.BuildingBlocks.Domain.TokenLifetimes? Lifetimes = null,
    string? PublicKeys = null);

/// <summary>
/// What the protocol layer (module 007) needs from module 008 (applications): authenticate a client of <b>this organization</b> (the same <c>client_id</c> may exist in several,
/// BRS-v1.1 A-03). Returns null for an unknown, disabled or expired client or a wrong secret, so all of them look the same. Without an implementation every client is refused.
/// </summary>
public interface IProtocolClientDirectory
{
    Task<ProtocolClient?> AuthenticateAsync(Guid organizationId, string clientId, string? clientSecret, CancellationToken cancellationToken);

    /// <summary>The active confidential client that holds a usable public key, for a request whose signed assertion OpenIddict has already verified against <see cref="ProtocolApplication.PublicKeys"/>; otherwise null.</summary>
    Task<ProtocolClient?> AuthenticateByKeyAsync(Guid organizationId, string clientId, CancellationToken cancellationToken) => Task.FromResult<ProtocolClient?>(null);

    /// <summary>The <b>active</b> application of this organization with that client id, or null (unknown or disabled).</summary>
    Task<ProtocolApplication?> FindAsync(Guid organizationId, string clientId, CancellationToken cancellationToken);

    /// <summary>The client id of the application with module 008's id, whatever its status; null when this organization has none.</summary>
    Task<string?> ClientIdOfAsync(Guid organizationId, Guid applicationId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>
    /// Whether any <b>active</b> application of this organization lists the origin for CORS (FR-APP-003, AS-APP-06, gap G-47; exact match on the canonical <c>scheme://host[:port]</c>). A preflight carries no client,
    /// so the organization's applications are asked together. False for anything else, and without an implementation.
    /// </summary>
    Task<bool> IsOriginAllowedAsync(Guid organizationId, string origin, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>
/// Ends the token families (authorizations, with their codes, access and refresh tokens) created under an SSO session (FR-OID-007, AS-AUT-05). Called when the session ends
/// (logout, suspension, password reset). Scoped to one organization; returns how many families were revoked.
/// </summary>
public interface ISessionTokenRevoker
{
    Task<int> RevokeForSessionAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken);
}

/// <summary>
/// Ends every token family and token of one client (FR-OID-007, BR-011): called when an application is disabled. Scoped to one organization; returns how many families and loose
/// tokens (client credentials) were revoked. An unknown client revokes nothing.
/// </summary>
public interface IUserTokenRevoker
{
    /// <summary>Revokes every token family and token of one user in one organization (suspension, BR-012). Returns how many families were revoked.</summary>
    Task<int> RevokeForUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Ends what a change of password ends (FR-USR-003): every family and token of the user, except that the session the change was made from keeps its families and its access tokens, which work until
    /// they expire (so the Account Portal behind it is not signed out); that session's refresh tokens end too. Without an override it ends everything, which is never less.
    /// </summary>
    Task<int> RevokeForUserExceptSessionAsync(Guid organizationId, Guid userId, Guid keepSessionId, CancellationToken cancellationToken) => RevokeForUserAsync(organizationId, userId, cancellationToken);
}

/// <summary>Ends what one application holds for one person (FR-CNS-003, BR-022): every token family and token of that person issued to that application. Nothing of the person's other applications or of anyone else is touched.</summary>
public interface IUserApplicationTokenRevoker
{
    /// <summary>Returns how many families were revoked. The application is the id its module (008) gave it.</summary>
    Task<int> RevokeForUserAndApplicationAsync(Guid organizationId, Guid userId, Guid applicationId, CancellationToken cancellationToken);
}

/// <summary>
/// The part of signing everyone out that needs the issuing process (FR-SES-013): the back-channel logouts of the sessions that are ending, signed with the organization's keys. It revokes nothing; the families
/// are ended by <see cref="IOrganizationTokenSweep"/> in the Worker, and until then the sign-out gate already refuses what they hold.
/// </summary>
public interface IOrganizationTokenRevoker
{
    /// <summary>Queues the logouts and returns how many person token families are still to be revoked by the sweep (machine clients' are not counted).</summary>
    Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>
/// The same part of signing everyone out, for a platform command that acts on another organization (FR-SES-013: AS-SES-27, AS-KEY-12 with <c>signOutEveryone</c>, AS-RLM-50 suspension).
/// <see cref="IOrganizationTokenRevoker"/> refuses any organization but the request's (it fails closed), and the request of a platform command belongs to the Platform Organization: this one acts
/// in the target's own scope, on its rows and with its issuer. It checks no authority: the calling command has done that. An organization that is not <c>Active</c> gets no logouts (its issuer
/// is not served) and 0 is returned; its sign-out gate and the Worker's sweep still apply.
/// </summary>
public interface ITenantTokenSignOut
{
    /// <summary>Queues the target's logouts; returns how many of its person token families are still to be revoked by the sweep.</summary>
    Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>The Worker's part of signing everyone out (FR-SES-013, AS-SES-28): revokes the token families of people's sessions and their tokens. Machine clients' tokens are not touched. Idempotent.</summary>
public interface IOrganizationTokenSweep
{
    /// <summary>Returns how many families were revoked.</summary>
    Task<int> SweepPersonsAsync(Guid organizationId, CancellationToken cancellationToken);
}

public interface IClientTokenRevoker
{
    Task<int> RevokeForClientAsync(Guid organizationId, string clientId, CancellationToken cancellationToken);
}

/// <summary>The person behind a usable account API token (FR-USR-003), and the live session it was issued under.</summary>
public sealed record AccountCaller(Guid UserId, Guid SessionId, IReadOnlyList<string> Amr);

/// <summary>The caller of the current account API request, or null. Filled by the account bearer middleware of module 007.</summary>
public interface IAccountCallerAccessor
{
    AccountCaller? Current { get; }
}

/// <summary>The caller behind a valid admin-API bearer token (FR-API-002): a user, or (<see cref="IsClient"/>) an integration client from a client-credentials token, in which case <c>UserId</c> is the application id, <c>AuthTime</c> is the issue time and <c>Amr</c> is empty (so step-up is never satisfied).</summary>
public sealed record AdminCaller(Guid UserId, DateTimeOffset AuthTime, IReadOnlyList<string> Amr, bool IsClient = false);

/// <summary>The caller of the current admin-API request, or null when the request carries no acceptable bearer token. Filled by the bearer middleware of module 007.</summary>
public interface IAdminCallerAccessor
{
    AdminCaller? Current { get; }
}
