using Microsoft.Extensions.DependencyInjection;

namespace Synvro.Bff;

/// <summary>
/// One application the BFF signs people in to (ADR-007, spec 018 proposal D1 to D3). The Console and the Account Portal share every line of sign-in, session and request checking and differ only
/// here: cookie names, the paths, the API a request is forwarded to, the scopes asked for and how the client is found. The two never share a cookie or a session.
/// </summary>
public sealed record BffProfile
{
    private BffProfile()
    {
    }

    public required string Name { get; init; }

    public required string SessionCookie { get; init; }

    public required string SignInCookie { get; init; }

    /// <summary>Authenticated with every sealed session and sign-in, so that a payload of one profile never opens as the other's.</summary>
    public required string SessionTag { get; init; }

    public required string SignInTag { get; init; }

    /// <summary>The paths of this profile's own sign-in, sign-out, user and proxy (<c>{PathPrefix}/login</c>, <c>/user</c>, <c>/logout</c>, <c>/api/*</c>).</summary>
    public required string PathPrefix { get; init; }

    /// <summary>Where the identity provider returns to: the redirect URI registered for the client is this path on the organization's own origin, exactly.</summary>
    public required string CallbackPath { get; init; }

    /// <summary>The API that <c>{PathPrefix}/api/*</c> is forwarded to.</summary>
    public required string ApiTarget { get; init; }

    /// <summary>The only place a sign-in may send the browser on: a path under this root.</summary>
    public required string ReturnRoot { get; init; }

    public required string SignedOutPath { get; init; }

    /// <summary>Paths under <see cref="ReturnRoot"/> that belong to the backend (the callback, the BFF and the API), never to the single page app.</summary>
    public required IReadOnlyList<string> BackendPaths { get; init; }

    /// <summary>The setting that names the built application.</summary>
    public required string AssetsSetting { get; init; }

    public required string Scope { get; init; }

    /// <summary>True when each organization has its own client, found in the vault (the Account Portal); false for the one configured sign-in client of the Console.</summary>
    public required bool ClientPerOrganization { get; init; }

    /// <summary>The Platform Organization has a Console and no Account Portal.</summary>
    public required bool ServesPlatform { get; init; }

    public required Func<IServiceProvider, BffOptions> Options { get; init; }

    public string ProxyPrefix => PathPrefix + "/api";

    public static BffProfile Console { get; } = new()
    {
        Name = "console",
        SessionCookie = "__Host-synvro_console",
        SignInCookie = "__Host-synvro_console_signin",
        SessionTag = "session",
        SignInTag = "signin",
        PathPrefix = "/bff",
        CallbackPath = "/bff/callback",
        ApiTarget = "/admin/v1",
        ReturnRoot = "/console/",
        SignedOutPath = "/console/signed-out",
        BackendPaths = [],
        AssetsSetting = "Console:AssetsPath",
        Scope = "openid profile admin",
        ClientPerOrganization = false,
        ServesPlatform = true,
        Options = services => services.GetRequiredService<BffOptions>(),
    };

    public static BffProfile Account { get; } = new()
    {
        Name = "account",
        SessionCookie = "__Host-synvro_account",
        SignInCookie = "__Host-synvro_account_signin",
        SessionTag = "account-session",
        SignInTag = "account-signin",
        PathPrefix = "/account/bff",
        CallbackPath = "/account/callback",
        ApiTarget = "/account/v1",
        ReturnRoot = "/account/",
        SignedOutPath = "/account/signed-out",
        BackendPaths = ["/account/bff", "/account/callback", "/account/v1"],
        AssetsSetting = "AccountPortal:AssetsPath",
        Scope = "openid profile email account",
        ClientPerOrganization = true,
        ServesPlatform = false,
        Options = services => services.GetRequiredService<AccountBffOptions>().Options,
    };
}

/// <summary>The settings of the Account Portal's BFF, kept apart from the Console's so that each can be configured, and left off, on its own.</summary>
public sealed record AccountBffOptions(BffOptions Options);

/// <summary>An organization's Account Portal client, read from the vault.</summary>
public sealed record BffClientCredentials(string ClientId, string Secret);

/// <summary>The Account Portal clients of the organizations (spec 018 section 7). The host reads them from the vault; the secret is never returned by an API or logged.</summary>
public interface IAccountPortalClients
{
    /// <summary>That organization's client, or null when it cannot be read. There is no sign-in without it.</summary>
    Task<BffClientCredentials?> GetAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>The token endpoint refused a sign-in: read the client again next time (its secret may have been replaced).</summary>
    void Forget(Guid organizationId);
}
