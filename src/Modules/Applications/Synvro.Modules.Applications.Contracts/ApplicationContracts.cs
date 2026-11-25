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

/// <summary>A list of URIs as the admin API shows it (<c>UriList</c>).</summary>
public sealed record UriListDto(IReadOnlyList<string> Values);

public sealed record ClientSecretRotated(Guid ApplicationId, Guid CredentialId);

public sealed record ClientSecretRevoked(Guid ApplicationId, Guid CredentialId);

/// <summary>A credential as the admin API lists it: state and dates only, never the secret or its hash. A credential past its expiry shows as Expired.</summary>
public sealed record CredentialInfoDto(Guid Id, string Kind, string State, DateTimeOffset? ExpiresAt, DateTimeOffset CreatedAt);

public sealed record ApplicationDto(Guid Id, string ClientId, string Name, string Type, string Status, IReadOnlyList<string> GrantTypes, IReadOnlyList<string> RedirectUris, IReadOnlyList<string> AllowedScopes, bool FirstParty = false, string? BackchannelLogoutUri = null, bool MfaRequired = false, [property: System.Text.Json.Serialization.JsonIgnore] int RowVersion = 0);

public sealed record ApplicationPage(IReadOnlyList<ApplicationDto> Items, string? NextCursor);

/// <summary>The secret is returned here once and never again (AS-APP-02).</summary>
public sealed record CreatedApplicationDto(ApplicationDto Application, string? ClientSecret);

public sealed record RotatedSecretDto(Guid ApplicationId, string ClientSecret, DateTimeOffset? PreviousExpiresAt, Guid CredentialId = default);

/// <summary>The bootstrap admin client. <c>ClientSecret</c> is set only on the call that created it: it is stored hashed and never shown again.</summary>
public sealed record BootstrapClient(Guid ApplicationId, string ClientId, string? ClientSecret);

/// <summary>
/// Creates the first admin credential of an organization when no person can yet (the platform organization at first-run setup): an <c>m2m</c> client with the <c>admin</c> scope, found by name so
/// repeating the call is safe. Not an HTTP operation and not a command: nothing outside bootstrap code may call it.
/// </summary>
public interface IBootstrapClientPort
{
    Task<BootstrapClient> EnsureAdminClientAsync(Guid organizationId, string name, CancellationToken cancellationToken);
}


/// <summary>
/// Creates an organization's first-party Account Portal client (a confidential <c>web</c> client, authorization code with PKCE, found by name so a repeat is safe). The secret is handed to
/// <c>storeSecret</c> before the client is committed: if storing fails nothing is created, and it is never returned. Not an HTTP operation and not a command.
/// </summary>
public interface IPortalClientPort
{
    Task<BootstrapClient> EnsurePortalClientAsync(Guid organizationId, string name, IReadOnlyList<string> redirectUris, Func<string, string, CancellationToken, Task> storeSecret, CancellationToken cancellationToken);
}
