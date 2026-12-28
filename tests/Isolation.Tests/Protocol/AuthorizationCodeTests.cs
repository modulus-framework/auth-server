using System.Collections.Specialized;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Protocol.Infrastructure;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>Authorization code + PKCE (FR-OID-002, AS-OID-02) through the real OpenIddict pipeline, with the session of module 011 and the applications of module 008 faked.</summary>
[Collection("postgres")]
public sealed partial class AuthorizationCodeTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();
    private const string Redirect = "https://spa.example.com/cb";
    private static readonly Guid SessionId = Guid.CreateVersion7();
    private const string PostLogout = "https://spa.example.com/bye";
    private const string SessionToken = "valid-session-token-for-tests-0123456789abcdefghij";

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    /// <summary>The request's organization by host, unless a job or a platform command set one for its own scope (as the production accessor allows).</summary>
    private sealed class HostAccessor(IHttpContextAccessor http) : IOrganizationContextAccessor, Synvro.BuildingBlocks.Infrastructure.Persistence.IOrganizationContextSetter
    {
        private IOrganizationContext? _set;

        public void Set(IOrganizationContext context) => _set = context;

        public IOrganizationContext? Current => _set ?? http.HttpContext?.Request.Host.Host switch
        {
            "a.auth.localhost" => new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")),
            "b.auth.localhost" => new Ctx(new OrganizationId(OrgB), "b", new Uri("https://b.auth.localhost/")),
            _ => null,
        };
    }

    private sealed class Apps : IProtocolClientDirectory
    {
        public HashSet<string> Disabled { get; } = [];

        /// <summary>The origins some active application of organization A lists (FR-APP-003, AS-APP-06).</summary>
        public HashSet<string> Origins { get; } = [];

        public Task<bool> IsOriginAllowedAsync(Guid organizationId, string origin, CancellationToken ct) =>
            Broken ? throw new InvalidOperationException("broken by the test") : Task.FromResult(organizationId == OrgA && Origins.Contains(origin));

        /// <summary>When set, <c>web-app</c> registered this back-channel logout endpoint.</summary>
        public string? WebAppBackchannelLogoutUri { get; set; }

        /// <summary>The directory cannot answer, as when the database is down.</summary>
        public bool Broken { get; set; }

        /// <summary><c>web-app</c> stands for the platform's admin sign-in client (FR-APP-008); no other client here may receive <c>admin</c> for a person.</summary>
        public bool WebAppMayActAsAdministrator { get; set; } = true;

        private static readonly string[] Code = ["authorization_code", "refresh_token"];

        public Task<ProtocolClient?> AuthenticateAsync(Guid organizationId, string clientId, string? clientSecret, CancellationToken ct) =>
            Broken ? throw new InvalidOperationException("broken by the test") : Task.FromResult<ProtocolClient?>(organizationId != OrgA ? null
                : clientId is "web-app" or "nopkce-app" or "rs-app" && clientSecret == "web-secret" ? new ProtocolClient(clientId, new HashSet<string> { "openid", "profile" })
                : clientId == "ops-bot" && clientSecret == "bot-secret" ? new ProtocolClient(clientId, new HashSet<string> { "admin", "orders.read" }, BotApplication)
                : null);

        public static readonly Guid BotApplication = Guid.CreateVersion7();

        public Task<ProtocolApplication?> FindAsync(Guid organizationId, string clientId, CancellationToken ct)
        {
            if (organizationId != OrgA)
            {
                return Task.FromResult<ProtocolApplication?>(null);
            }

            if (Disabled.Contains(clientId))
            {
                return Task.FromResult<ProtocolApplication?>(null);
            }

            var scopes = new HashSet<string> { "openid", "profile", "email", "offline_access", "orders.read", "admin", "roles", "permissions", "groups" };
            ProtocolApplication? app = clientId switch
            {
                "spa-app" => new ProtocolApplication("spa-app", false, true, [Redirect], scopes, Code.ToHashSet(), [PostLogout]),
                "web-app" => new ProtocolApplication("web-app", true, true, ["https://web.example.com/cb"], scopes, Code.ToHashSet(), BackchannelLogoutUri: WebAppBackchannelLogoutUri, MayActAsAdministrator: WebAppMayActAsAdministrator),
                "nopkce-app" => new ProtocolApplication("nopkce-app", true, true, ["https://web.example.com/cb"], scopes, Code.ToHashSet(), RequirePkce: false),
                "public-nopkce" => new ProtocolApplication("public-nopkce", false, true, [Redirect], scopes, Code.ToHashSet(), RequirePkce: false),
                "rs-app" => new ProtocolApplication("rs-app", true, true, ["https://web.example.com/cb"], scopes, Code.ToHashSet(), BackchannelLogoutUri: "https://web.example.com/bcl", IdTokenSigningAlg: "RS256"),
                "third-party" => new ProtocolApplication("third-party", false, false, [Redirect], scopes, Code.ToHashSet()),
                "m2m-app" => new ProtocolApplication("m2m-app", true, true, [], scopes, new HashSet<string> { "client_credentials" }),
                "ops-bot" => new ProtocolApplication("ops-bot", true, true, [], scopes, new HashSet<string> { "client_credentials" }),
                _ => null,
            };
            return Task.FromResult(app is null ? null : app with { ApplicationId = ApplicationIdOf(clientId) });
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Guid> ApplicationIds = new() { ["ops-bot"] = BotApplication };

        public static Guid ApplicationIdOf(string clientId) => ApplicationIds.GetOrAdd(clientId, _ => Guid.CreateVersion7());
    }

    private sealed class Sessions : ISessionService
    {
        public DateTimeOffset AuthTime { get; set; } = DateTimeOffset.UtcNow;

        public string[] Amr { get; set; } = ["pwd"];

        public bool PastItsLifetime { get; set; }

        public DateTimeOffset? SignedOutAt { get; set; }

        public Task<DateTimeOffset?> SignedOutBeforeAsync(Guid organizationId, CancellationToken ct) => Task.FromResult(organizationId == OrgA ? SignedOutAt : null);

        public Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken ct) =>
            Task.FromResult(!PastItsLifetime && organizationId == OrgA && sessionId == SessionId);

        public Task<CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken ct) => throw new NotSupportedException();

        public Task<SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken ct) =>
            Task.FromResult<SessionInfo?>(token == SessionToken && organizationId == OrgA ? new SessionInfo(SessionId, User, AuthTime, Amr) : null);

        public List<(Guid Organization, string? Token)> Revoked { get; } = [];

        public Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken ct)
        {
            Revoked.Add((organizationId, token));
            return Task.FromResult(true);
        }

        public List<Guid> RevokedIds { get; } = [];

        public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken ct)
        {
            RevokedIds.Add(sessionId);
            return Task.FromResult(true);
        }

        public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken ct) => Task.FromResult(0);
    }

    /// <summary>Module 001's issuer lookup: organization A is served at its host unless the test makes it inactive.</summary>
    private sealed class Issuers : Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationIssuers
    {
        public bool Inactive { get; set; }

        public Task<Uri?> FindActiveAsync(Guid organizationId, CancellationToken ct) =>
            Task.FromResult<Uri?>(!Inactive && organizationId == OrgA ? new Uri("https://a.auth.localhost/") : null);
    }

    private sealed class Profiles : IUserProfileReader
    {
        public bool Active { get; set; } = true;

        public Task<UserProfile?> FindAsync(Guid organizationId, Guid userId, CancellationToken ct) =>
            Task.FromResult<UserProfile?>(Active && organizationId == OrgA && userId == User ? new UserProfile(User, "ada", "Ada Lovelace", "en", "Europe/London", "ada@example.com", true) : null);
    }

    /// <summary>The host's clock, OpenIddict's included.</summary>
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
    }

    /// <summary>The organization quota of the admin API in these tests: above the 600 of one principal, low enough to reach with two (AS-API-10). The product default is 3,000.</summary>
    private const int AdminOrganizationQuota = 700;

    private readonly Clock _clock = new();

    /// <summary>When set, the lifetime of the access tokens issued from then on, whatever the product decided.</summary>
    private TimeSpan? _accessTokenLifetime;

    private IHost _host = null!;
    private readonly Sessions _sessions = new();
    private readonly Profiles _profiles = new();
    private readonly ClaimsSource _claims = new();
    private readonly Apps _apps = new();
    private readonly Resources _resources = new();
    private readonly Issuers _issuers = new();

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddHttpContextAccessor();
                    s.AddSingleton<TimeProvider>(_clock);
                    s.AddScoped<HostAccessor>();
                    s.AddScoped<IOrganizationContextAccessor>(sp => sp.GetRequiredService<HostAccessor>());
                    s.AddScoped<Synvro.BuildingBlocks.Infrastructure.Persistence.IOrganizationContextSetter>(sp => sp.GetRequiredService<HostAccessor>());
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationIssuers>(_issuers);
                    s.AddSingleton<ISessionService>(_sessions);
                    s.AddSingleton<IUserProfileReader>(_profiles);
                    s.AddSingleton<Synvro.Modules.Authorization.Contracts.IClaimsResolver>(_claims);
                    s.AddProtocolModule(new ProtocolOptions(RequireHttps: false, AdminOrganizationPerMinute: AdminOrganizationQuota));
                    s.AddOpenIddict().AddServer(server => server.AddEventHandler<OpenIddict.Server.OpenIddictServerEvents.ProcessSignInContext>(handler => handler
                        .UseInlineHandler(context =>
                        {
                            if (_accessTokenLifetime is { } lifetime)
                            {
                                OpenIddict.Abstractions.OpenIddictExtensions.SetAccessTokenLifetime(context.Principal!, lifetime);
                            }

                            return default;
                        })
                        .SetOrder(int.MinValue + 100_000)));
                    s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                    s.AddSingleton<IProtocolClientDirectory>(_apps);
                    s.AddSingleton<IResourceDirectory>(_resources);
                    s.AddSingleton<NpgsqlDataSource>(pg.App);
                })
                .Configure(app =>
                {
                    app.Use((http, next) =>
                    {
                        http.Connection.RemoteIpAddress = System.Net.IPAddress.TryParse(http.Request.Headers[AddressHeader].ToString(), out var address) ? address : null;
                        return next(http);
                    });
                    app.UseRouting();
                    app.UseProtocol();
                    app.UseEndpoints(e =>
                    {
                        e.MapProtocolEndpoints();
                        e.MapGet("/admin/v1/ping", (IAdminCallerAccessor caller, IStepUpVerifier stepUp, CancellationToken ct) => stepUp.IsSatisfiedAsync(ct).ContinueWith(t => Results.Ok(new { user = caller.Current?.UserId, client = caller.Current?.IsClient, amr = caller.Current?.Amr, stepUp = t.Result }), ct));
                        e.MapPost("/test/revoke-user", async (IUserTokenRevoker revoker) => Results.Ok(await revoker.RevokeForUserAsync(OrgA, User, default)));
                        e.MapPost("/test/revoke-session", async (ISessionTokenRevoker revoker) => Results.Ok(await revoker.RevokeForSessionAsync(OrgA, SessionId, default)));
                        e.MapPost("/test/sweep-organization", async () => Results.Ok(await new PersonTokenSweep(pg.App).SweepPersonsAsync(OrgA, default)));
                        e.MapPost("/test/tenant-sign-out", async (ITenantTokenSignOut tenant) => Results.Ok(await tenant.QueueSignOutAsync(OrgA, default)));
                        e.MapPost("/test/own-sign-out-of-a", async (IOrganizationTokenRevoker own) => Results.Ok(await own.QueueSignOutAsync(OrgA, default)));
                        e.MapPost("/test/revoke-client/{clientId}", async (string clientId, IClientTokenRevoker revoker) => Results.Ok(await revoker.RevokeForClientAsync(OrgA, clientId, default)));
                    });
                }))
            .StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient Client(string organization = "a")
    {
        var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };
        return client;
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (verifier, challenge);
    }

    private static string AuthorizeUrl(string clientId = "spa-app", string redirect = Redirect, string scope = "openid profile", string challenge = "", string method = "S256", string extra = "", string responseType = "code") =>
        $"/connect/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(redirect)}&response_type={responseType}&scope={Uri.EscapeDataString(scope)}&state=xyz&nonce=n-0S6_WzA2Mj"
        + (challenge.Length > 0 ? $"&code_challenge={challenge}&code_challenge_method={method}" : string.Empty) + extra;

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, bool withSession)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (withSession)
        {
            request.Headers.Add("Cookie", $"__Host-synvro_session={SessionToken}");
        }

        return await client.SendAsync(request);
    }

    private static readonly Uri Base = new("https://a.auth.localhost");

    private static Uri Abs(Uri uri) => uri.IsAbsoluteUri ? uri : new Uri(Base, uri);

    private static NameValueCollection Query(Uri uri) => System.Web.HttpUtility.ParseQueryString(Abs(uri).Query);

    private static string PathOf(Uri uri) => Abs(uri).AbsolutePath;

    /// <summary>The OAuth error of a response: from the redirect (error in the query) or from OpenIddict's direct error response (body).</summary>
    private static async Task<string?> ErrorOf(HttpResponseMessage response)
    {
        if (response.Headers.Location is { } location)
        {
            if (Query(location)["error"] is { } fromRedirect)
            {
                return fromRedirect;
            }

            // Response types that carry tokens answer in the fragment.
            if (location.IsAbsoluteUri && System.Web.HttpUtility.ParseQueryString(location.Fragment.TrimStart('#'))["error"] is { } fromFragment)
            {
                return fromFragment;
            }
        }

        var body = await response.Content.ReadAsStringAsync();
        var match = System.Text.RegularExpressions.Regex.Match(body, "error:(\\w+)|\"error\"\\s*:\\s*\"(\\w+)\"");
        return match.Success ? (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value) : null;
    }

    private async Task<string> CodeAsync(string challenge, string clientId = "spa-app", string scope = "openid profile")
    {
        var response = await GetAsync(Client(), AuthorizeUrl(clientId, scope: scope, challenge: challenge, redirect: clientId == "web-app" ? "https://web.example.com/cb" : Redirect), withSession: true);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        var code = Query(response.Headers.Location!)["code"];
        Assert.False(string.IsNullOrEmpty(code), response.Headers.Location?.ToString());
        return code!;
    }

    private static Task<HttpResponseMessage> ExchangeAsync(HttpClient client, string code, string verifier, string clientId = "spa-app", string redirect = Redirect, string? secret = null)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = redirect };
        if (secret is not null) { form["client_secret"] = secret; }
        return client.PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    // ----- authorize -----

    [Fact]
    [Trait("FR", "FR-AUT-003")]
    public async Task Without_a_session_the_user_is_sent_to_the_login_page_and_back()
    {
        var (_, challenge) = Pkce();
        var response = await GetAsync(Client(), AuthorizeUrl(challenge: challenge), withSession: false);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal("/auth/login", PathOf(location));
        var returnUrl = Query(location)["return_url"]!;
        Assert.StartsWith("/connect/authorize?", returnUrl, StringComparison.Ordinal);
        Assert.Contains("client_id=spa-app", returnUrl, StringComparison.Ordinal);
    }

    // AS-AUT-04: prompt=none without a session is login_required, delivered to the redirect URI.
    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-04")]
    public async Task Prompt_none_without_a_session_returns_login_required_to_the_client()
    {
        var (_, challenge) = Pkce();
        var response = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: "&prompt=none"), withSession: false);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(Redirect, Abs(response.Headers.Location!).ToString(), StringComparison.Ordinal);
        Assert.Equal("login_required", Query(response.Headers.Location!)["error"]);
        Assert.Equal("xyz", Query(response.Headers.Location!)["state"]);
    }

    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-04")]
    public async Task Prompt_none_with_a_session_issues_a_code_silently()
    {
        var (_, challenge) = Pkce();
        var response = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: "&prompt=none"), withSession: true);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.False(string.IsNullOrEmpty(Query(response.Headers.Location!)["code"]));
    }

    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-04")]
    public async Task A_session_older_than_max_age_asks_for_login_again()
    {
        _sessions.AuthTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        var (_, challenge) = Pkce();

        var stale = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: "&max_age=60"), withSession: true);
        Assert.Equal("/auth/login", PathOf(stale.Headers.Location!));

        var fresh = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: "&max_age=3600"), withSession: true);
        Assert.Equal(Redirect, Abs(fresh.Headers.Location!).GetLeftPart(UriPartial.Path));
    }

    [Fact]
    [Trait("FR", "FR-AUT-003")]
    public async Task Prompt_login_forces_a_new_login_even_with_a_session_without_looping()
    {
        var (_, challenge) = Pkce();
        var response = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: "&prompt=login"), withSession: true);

        Assert.Equal("/auth/login", PathOf(response.Headers.Location!));
        Assert.DoesNotContain("prompt=login", Query(response.Headers.Location!)["return_url"]!, StringComparison.Ordinal);
    }

    // AS-OID-02: PKCE is mandatory and S256 only.
    [Theory]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-02")]
    [InlineData("", "S256")]
    [InlineData("abc", "plain")]
    public async Task Missing_or_plain_pkce_is_invalid_request(string challenge, string method)
    {
        var url = AuthorizeUrl(challenge: challenge.Length == 0 ? string.Empty : Pkce().Challenge, method: method);
        var response = await GetAsync(Client(), url, withSession: true);

        Assert.NotEqual(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("invalid_request", await ErrorOf(response));
    }

    // AS-OID-03: response types other than code are unsupported for every client.
    [Theory]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-03")]
    [InlineData("token")]
    [InlineData("id_token")]
    [InlineData("code id_token")]
    public async Task Implicit_and_hybrid_response_types_are_unsupported(string responseType)
    {
        var response = await GetAsync(Client(), AuthorizeUrl(challenge: Pkce().Challenge, responseType: responseType), withSession: true);

        Assert.Equal("unsupported_response_type", await ErrorOf(response));
        var answer = response.Headers.Location?.ToString() ?? string.Empty;
        Assert.DoesNotContain("access_token=", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("id_token=", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("code=", answer, StringComparison.Ordinal);
    }

    // AS-OID-08: exact redirect URI; an unregistered one never receives anything (no redirect at all).
    [Theory]
    [Trait("FR", "FR-OID-006")]
    [Trait("AS", "AS-OID-08")]
    [InlineData("https://spa.example.com/cb/extra")]
    [InlineData("https://evil.example.com/cb")]
    [InlineData("https://spa.example.com/CB")]
    public async Task An_unregistered_redirect_uri_is_never_redirected_to(string redirect)
    {
        var response = await GetAsync(Client(), AuthorizeUrl(redirect: redirect, challenge: Pkce().Challenge), withSession: true);

        Assert.NotEqual(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    // Request objects are not supported. A registered client is told so at its redirect address (OIDC Core 3.1.2.6, AS-OID-13); anyone else gets no redirect.
    [Theory]
    [Trait("FR", "FR-OID-006")]
    [Trait("AS", "AS-OID-13")]
    [InlineData("request", "eyJhbGciOiJub25lIn0.eyJzY29wZSI6Im9wZW5pZCJ9.", "request_not_supported")]
    [InlineData("request_uri", "https://spa.example.com/request.jwt", "request_uri_not_supported")]
    public async Task A_request_object_is_refused_at_the_registered_redirect_address_only(string parameter, string value, string error)
    {
        var extra = $"&{parameter}={Uri.EscapeDataString(value)}";

        var response = await GetAsync(Client(), AuthorizeUrl(challenge: Pkce().Challenge, extra: extra), withSession: true);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(Redirect, response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(error, await ErrorOf(response));
        Assert.DoesNotContain("code=", response.Headers.Location.Query, StringComparison.Ordinal);

        var elsewhere = await GetAsync(Client(), AuthorizeUrl(redirect: "https://evil.example.com/cb", challenge: Pkce().Challenge, extra: extra), withSession: true);
        Assert.Null(elsewhere.Headers.Location);
        var unknown = await GetAsync(Client(), AuthorizeUrl(clientId: "nobody", challenge: Pkce().Challenge, extra: extra), withSession: true);
        Assert.Null(unknown.Headers.Location);
    }

    [Theory]
    [Trait("FR", "FR-OID-006")]
    [InlineData("nobody")]
    [InlineData("m2m-app")]
    public async Task An_unknown_client_or_one_without_the_code_grant_gets_no_redirect(string clientId)
    {
        var response = await GetAsync(Client(), AuthorizeUrl(clientId: clientId, challenge: Pkce().Challenge), withSession: true);

        Assert.Null(response.Headers.Location);
        Assert.False(response.IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-006")]
    public async Task A_scope_the_application_may_not_request_is_refused()
    {
        var response = await GetAsync(Client(), AuthorizeUrl(scope: "openid admin.everything", challenge: Pkce().Challenge), withSession: true);

        // The client is known and the address registered: the error goes back there, with the issuer (RFC 6749 4.1.2.1, RFC 9207).
        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(Redirect, response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal("invalid_scope", await ErrorOf(response));
        Assert.Equal("https://a.auth.localhost/", Query(response.Headers.Location)["iss"]);
    }

    // Until the consent module exists, third-party applications cannot silently receive codes (fail closed).
    [Fact]
    [Trait("FR", "FR-CNS-001")]
    public async Task A_third_party_application_is_denied_until_consent_exists()
    {
        var response = await GetAsync(Client(), AuthorizeUrl(clientId: "third-party", challenge: Pkce().Challenge), withSession: true);

        Assert.Equal("access_denied", await ErrorOf(response));
    }

    [Fact]
    [Trait("FR", "FR-OID-001")]
    public async Task A_client_of_one_organization_is_unknown_in_another()
    {
        var response = await GetAsync(Client("b"), AuthorizeUrl(challenge: Pkce().Challenge), withSession: true);

        Assert.Null(response.Headers.Location);
        Assert.False(response.IsSuccessStatusCode);
    }

    // ----- token -----

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-02")]
    public async Task The_code_is_exchanged_for_tokens_with_the_right_verifier()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge);

        var response = await ExchangeAsync(Client(), code, verifier);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = await JsonAsync(response);
        Assert.Equal("Bearer", body.GetProperty("token_type").GetString(), ignoreCase: true);
        var jwks = new JsonWebKeySet(await (await Client().GetAsync("/connect/jwks")).Content.ReadAsStringAsync());
        var parameters = new TokenValidationParameters { ValidIssuer = "https://a.auth.localhost/", IssuerSigningKeys = jwks.GetSigningKeys(), ValidateAudience = false };
        var handler = new JsonWebTokenHandler();
        var access = (JsonWebToken)(await handler.ValidateTokenAsync(body.GetProperty("access_token").GetString()!, parameters)).SecurityToken;
        Assert.Equal(User.ToString(), access.Subject);

        var id = await handler.ValidateTokenAsync(body.GetProperty("id_token").GetString()!, new TokenValidationParameters { ValidIssuer = "https://a.auth.localhost/", IssuerSigningKeys = jwks.GetSigningKeys(), ValidAudience = "spa-app" });
        Assert.True(id.IsValid, id.Exception?.Message);
        var idToken = (JsonWebToken)id.SecurityToken;
        Assert.Equal("n-0S6_WzA2Mj", idToken.GetClaim("nonce").Value);
        Assert.Equal(User.ToString(), idToken.Subject);
        Assert.Contains("pwd", idToken.Claims.Where(c => c.Type == "amr").Select(c => c.Value));
        Assert.NotNull(idToken.GetClaim("auth_time"));
    }

    // AS-OID-02: the code is single-use.
    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-02")]
    public async Task A_code_can_be_used_only_once()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge);

        Assert.True((await ExchangeAsync(Client(), code, verifier)).IsSuccessStatusCode);
        var second = await ExchangeAsync(Client(), code, verifier);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal("invalid_grant", (await JsonAsync(second)).GetProperty("error").GetString());
    }

    // ----- refresh tokens (AS-OID-04) -----

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string refreshToken, string clientId = "spa-app", string? secret = null, string? scope = null)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = clientId };
        if (secret is not null) { form["client_secret"] = secret; }
        if (scope is not null) { form["scope"] = scope; }
        return client.PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    private async Task<string> RefreshTokenAsync(string clientId = "spa-app", string scope = "openid offline_access", string? secret = null)
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, clientId, scope);
        var response = await ExchangeAsync(Client(), code, verifier, clientId, clientId == "web-app" ? "https://web.example.com/cb" : Redirect, secret);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await JsonAsync(response)).GetProperty("refresh_token").GetString()!;
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-04")]
    public async Task A_refresh_token_is_rotated_on_every_use()
    {
        var first = await RefreshTokenAsync();

        var response = await RefreshAsync(Client(), first);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = await JsonAsync(response);
        var second = body.GetProperty("refresh_token").GetString();
        Assert.NotEqual(first, second);
        Assert.False(string.IsNullOrEmpty(body.GetProperty("access_token").GetString()));
        Assert.True((await RefreshAsync(Client(), second!)).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-19")]
    public async Task A_refresh_token_is_refused_once_its_sign_in_session_is_past_its_lifetime()
    {
        var refresh = await RefreshTokenAsync();
        _sessions.PastItsLifetime = true;

        var response = await RefreshAsync(Client(), refresh);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_grant", await ErrorOf(response));
        Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-19")]
    public async Task A_code_is_not_exchanged_once_its_sign_in_session_is_past_its_lifetime()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge);
        _sessions.PastItsLifetime = true;

        var response = await ExchangeAsync(Client(), code, verifier);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_grant", await ErrorOf(response));
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-04")]
    public async Task Using_a_refresh_token_twice_revokes_the_whole_family()
    {
        var first = await RefreshTokenAsync();
        var rotated = (await JsonAsync(await RefreshAsync(Client(), first))).GetProperty("refresh_token").GetString()!;
        long reuses = 0;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "synvro.protocol.refresh_reuse.total")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref reuses, value));
        listener.Start();

        var replay = await RefreshAsync(Client(), first);
        Assert.True(Interlocked.Read(ref reuses) >= 1, "FR-OPS-003: presenting a redeemed refresh token again must be counted");

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal("invalid_grant", (await JsonAsync(replay)).GetProperty("error").GetString());
        // The token issued by the legitimate rotation is revoked too: the thief and the owner both have to sign in again.
        var afterReuse = await RefreshAsync(Client(), rotated);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, afterReuse.StatusCode);
        Assert.Equal("invalid_grant", (await JsonAsync(afterReuse)).GetProperty("error").GetString());

        // AS-AUD-07: the reuse is on record against the person, and the database raised a security event from the record.
        await using var stored = pg.Migrator.CreateCommand(
            "SELECT count(*) FROM audit.security_events e JOIN audit.audit_events a ON a.id = (e.data_jsonb ->> 'auditEventId')::uuid " +
            "WHERE e.organization_id = @o AND e.type = 'refresh_reuse_detected' AND e.subject_ref = @u AND a.action = 'token.refresh.reuse' AND a.actor_type = 'application'");
        stored.Parameters.AddWithValue("o", OrgA);
        stored.Parameters.AddWithValue("u", User.ToString());
        Assert.True((long)(await stored.ExecuteScalarAsync())! >= 1, "FR-AUD-005: a refresh token reuse raises a security event");
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-04")]
    public async Task A_refresh_token_cannot_be_used_by_another_client_or_organization()
    {
        var token = await RefreshTokenAsync();

        Assert.False((await RefreshAsync(Client(), token, clientId: "third-party")).IsSuccessStatusCode);
        Assert.False((await RefreshAsync(Client("b"), token)).IsSuccessStatusCode);
        // Failed attempts by others do not burn the token for its owner.
        Assert.True((await RefreshAsync(Client(), token)).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-04")]
    public async Task A_confidential_client_must_authenticate_to_refresh()
    {
        var token = await RefreshTokenAsync("web-app", secret: "web-secret");

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await RefreshAsync(Client(), token, "web-app")).StatusCode);
        Assert.True((await RefreshAsync(Client(), token, "web-app", "web-secret")).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-04")]
    public async Task Without_offline_access_no_refresh_token_is_issued()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, scope: "openid");

        var body = await JsonAsync(await ExchangeAsync(Client(), code, verifier));

        Assert.False(body.TryGetProperty("refresh_token", out _));
    }

    // ----- introspection and revocation (AS-OID-05) -----

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string token, string clientId, string? secret, string? hint = null)
    {
        var form = new Dictionary<string, string> { ["token"] = token, ["client_id"] = clientId };
        if (secret is not null) { form["client_secret"] = secret; }
        if (hint is not null) { form["token_type_hint"] = hint; }
        return client.PostAsync(path, new FormUrlEncodedContent(form));
    }

    private async Task<(string Access, string Refresh)> WebTokensAsync()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, "web-app", "openid offline_access");
        var body = await JsonAsync(await ExchangeAsync(Client(), code, verifier, "web-app", "https://web.example.com/cb", "web-secret"));
        return (body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-05")]
    public async Task Introspection_needs_client_authentication()
    {
        var (access, _) = await WebTokensAsync();

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await PostAsync(Client(), "/connect/introspect", access, "web-app", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await PostAsync(Client(), "/connect/introspect", access, "web-app", "wrong")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await PostAsync(Client(), "/connect/introspect", access, "spa-app", null)).StatusCode); // public client
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await PostAsync(Client("b"), "/connect/introspect", access, "web-app", "web-secret")).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-05")]
    public async Task A_revoked_refresh_token_is_inactive_and_cannot_be_used()
    {
        var (_, refresh) = await WebTokensAsync();
        var before = await JsonAsync(await PostAsync(Client(), "/connect/introspect", refresh, "web-app", "web-secret"));
        Assert.True(before.GetProperty("active").GetBoolean());

        Assert.True((await PostAsync(Client(), "/connect/revoke", refresh, "web-app", "web-secret")).IsSuccessStatusCode);

        var after = await JsonAsync(await PostAsync(Client(), "/connect/introspect", refresh, "web-app", "web-secret"));
        Assert.False(after.GetProperty("active").GetBoolean());
        Assert.False((await RefreshAsync(Client(), refresh, "web-app", "web-secret")).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-05")]
    public async Task A_revoked_access_token_is_inactive()
    {
        var (access, _) = await WebTokensAsync();
        var before = await JsonAsync(await PostAsync(Client(), "/connect/introspect", access, "web-app", "web-secret"));
        Assert.True(before.GetProperty("active").GetBoolean());

        Assert.True((await PostAsync(Client(), "/connect/revoke", access, "web-app", "web-secret")).IsSuccessStatusCode);

        var after = await JsonAsync(await PostAsync(Client(), "/connect/introspect", access, "web-app", "web-secret"));
        Assert.False(after.GetProperty("active").GetBoolean());
    }

    // G-44, proposal-offline-token-window.md: option B relies on introspection answering "inactive" for every way a token can be ended. One case per way.
    [Theory]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-05")]
    [InlineData("/test/revoke-user")]            // a user is suspended or their tokens are ended by an administrator
    [InlineData("/test/revoke-session")]         // a session ends (logout, password reset)
    [InlineData("/test/revoke-client/web-app")]  // the application is disabled
    [InlineData("/test/sweep-organization")]     // the Worker's part of signing everyone out
    public async Task Introspection_is_inactive_for_an_access_token_ended_in_any_way(string ending)
    {
        var (access, refresh) = await WebTokensAsync();
        Assert.True(await IsActiveAsync(access));
        Assert.True(await IsActiveAsync(refresh));

        Assert.True((await JsonAsync(await Client().PostAsync(ending, null))).GetInt32() >= 1);

        Assert.False(await IsActiveAsync(access));
        Assert.False(await IsActiveAsync(refresh));
    }

    // Between the sign-out of everyone (the gate is set at once) and the Worker's sweep, introspection must already say "inactive".
    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-26")]
    public async Task Introspection_is_inactive_after_the_sign_out_gate_even_before_the_sweep()
    {
        var (access, refresh) = await WebTokensAsync();
        Assert.True(await IsActiveAsync(access));

        _sessions.SignedOutAt = DateTimeOffset.UtcNow.AddHours(-3); // a sign-out before this sign-in: nothing changes
        Assert.True(await IsActiveAsync(access));

        _sessions.SignedOutAt = DateTimeOffset.UtcNow.AddMinutes(1);

        Assert.False(await IsActiveAsync(access));
        Assert.False(await IsActiveAsync(refresh));
    }

    // G-27: exchanging such a refresh token was refused already; introspection must say so too, so an API that asks about it is not told "active".
    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-19")]
    public async Task Introspection_is_inactive_for_a_refresh_token_whose_sign_in_is_past_its_lifetime()
    {
        var (access, refresh) = await WebTokensAsync();
        Assert.True(await IsActiveAsync(refresh));

        _sessions.PastItsLifetime = true;

        Assert.False(await IsActiveAsync(refresh));
        // The access token was issued with the time left of the session as its lifetime, so it ends by itself; nothing changes for it here.
        Assert.True(await IsActiveAsync(access));
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-05")]
    public async Task Userinfo_answers_for_a_valid_token_and_is_401_once_it_is_revoked()
    {
        var (access, _) = await WebTokensAsync();
        HttpRequestMessage Request() => new(HttpMethod.Get, "/connect/userinfo") { Headers = { Authorization = new("Bearer", access) } };

        var ok = await Client().SendAsync(Request());
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(User.ToString(), (await JsonAsync(ok)).GetProperty("sub").GetString());
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client("b").SendAsync(Request())).StatusCode);

        await PostAsync(Client(), "/connect/revoke", access, "web-app", "web-secret");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(Request())).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-05")]
    public async Task A_client_cannot_revoke_the_token_of_another_client()
    {
        var (_, refresh) = await WebTokensAsync();

        await PostAsync(Client(), "/connect/revoke", refresh, "web-app", "wrong");
        var other = await PostAsync(Client(), "/connect/revoke", refresh, "spa-app", null);

        Assert.False(other.IsSuccessStatusCode && !(await JsonAsync(await PostAsync(Client(), "/connect/introspect", refresh, "web-app", "web-secret"))).GetProperty("active").GetBoolean());
        Assert.True((await RefreshAsync(Client(), refresh, "web-app", "web-secret")).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-02")]
    public async Task A_wrong_verifier_is_invalid_grant_and_does_not_burn_the_code()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge);

        var wrong = await ExchangeAsync(Client(), code, Pkce().Verifier);
        Assert.Equal("invalid_grant", (await JsonAsync(wrong)).GetProperty("error").GetString());
        Assert.True((await ExchangeAsync(Client(), code, verifier)).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-006")]
    public async Task The_redirect_uri_at_the_token_endpoint_must_match_the_one_at_authorize()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge);

        var response = await ExchangeAsync(Client(), code, verifier, redirect: "https://spa.example.com/other");

        Assert.Equal("invalid_grant", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    [Trait("FR", "FR-OID-006")]
    public async Task A_code_cannot_be_redeemed_by_a_different_client()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge);

        var response = await ExchangeAsync(Client(), code, verifier, clientId: "third-party");

        Assert.False(response.IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-001")]
    public async Task A_code_from_one_organization_is_rejected_by_another()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge);

        var response = await ExchangeAsync(Client("b"), code, verifier);

        Assert.False(response.IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    public async Task A_confidential_client_must_authenticate_at_the_token_endpoint()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, clientId: "web-app");

        var without = await ExchangeAsync(Client(), code, verifier, clientId: "web-app", redirect: "https://web.example.com/cb");
        Assert.False(without.IsSuccessStatusCode);

        var (verifier2, challenge2) = Pkce();
        var code2 = await CodeAsync(challenge2, clientId: "web-app");
        var with = await ExchangeAsync(Client(), code2, verifier2, clientId: "web-app", redirect: "https://web.example.com/cb", secret: "web-secret");
        Assert.True(with.IsSuccessStatusCode, await with.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    public async Task Without_the_openid_scope_no_id_token_is_issued()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, scope: "profile");

        var body = await JsonAsync(await ExchangeAsync(Client(), code, verifier));

        Assert.False(body.TryGetProperty("id_token", out _));
        Assert.True(body.TryGetProperty("access_token", out _));
    }

    // ----- claims by scope (FR-OID-004) -----

    [Fact]
    [Trait("FR", "FR-OID-004")]
    [Trait("AS", "AS-OID-06")]
    public async Task Profile_claims_reach_the_id_token_only_with_their_scope()
    {
        var (verifier, challenge) = Pkce();
        var body = await JsonAsync(await ExchangeAsync(Client(), await CodeAsync(challenge, scope: "openid profile"), verifier));

        var id = new JsonWebToken(body.GetProperty("id_token").GetString()!);
        Assert.Equal("Ada Lovelace", id.GetClaim("name").Value);
        Assert.Equal("ada", id.GetClaim("preferred_username").Value);
        Assert.Equal("Europe/London", id.GetClaim("zoneinfo").Value);
        Assert.False(id.TryGetClaim("email", out _));
        Assert.False(new JsonWebToken(body.GetProperty("access_token").GetString()!).TryGetClaim("name", out _));
    }

    [Fact]
    [Trait("FR", "FR-OID-004")]
    public async Task Email_claims_need_the_email_scope()
    {
        var (verifier, challenge) = Pkce();
        var body = await JsonAsync(await ExchangeAsync(Client(), await CodeAsync(challenge, scope: "openid email"), verifier));

        var id = new JsonWebToken(body.GetProperty("id_token").GetString()!);
        Assert.Equal("ada@example.com", id.GetClaim("email").Value);
        // OIDC Core 5.1: a JSON boolean. Strict libraries refuse the token when it is the text "true".
        using var payload = System.Text.Json.JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(id.EncodedPayload));
        Assert.Equal(System.Text.Json.JsonValueKind.True, payload.RootElement.GetProperty("email_verified").ValueKind);
        Assert.False(id.TryGetClaim("name", out _));
    }

    [Fact]
    [Trait("FR", "FR-OID-004")]
    public async Task Userinfo_returns_the_claims_of_the_granted_scopes_only()
    {
        var (verifier, challenge) = Pkce();
        var body = await JsonAsync(await ExchangeAsync(Client(), await CodeAsync(challenge, scope: "openid profile"), verifier));
        var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo") { Headers = { Authorization = new("Bearer", body.GetProperty("access_token").GetString()) } };

        var info = await JsonAsync(await Client().SendAsync(request));

        Assert.Equal("Ada Lovelace", info.GetProperty("name").GetString());
        Assert.False(info.TryGetProperty("email", out _));
    }

    [Fact]
    [Trait("FR", "FR-OID-004")]
    public async Task A_user_who_is_no_longer_active_gets_no_tokens_from_a_refresh_token()
    {
        var (_, refresh) = await WebTokensAsync();
        _profiles.Active = false;

        var response = await RefreshAsync(Client(), refresh, "web-app", "web-secret");

        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal("invalid_grant", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    [Trait("FR", "FR-OID-007")]
    [Trait("AS", "AS-OID-10")]
    public async Task A_suspended_user_is_refused_at_userinfo_even_with_a_valid_token()
    {
        var (access, _) = await WebTokensAsync();
        HttpRequestMessage Request() => new(HttpMethod.Get, "/connect/userinfo") { Headers = { Authorization = new("Bearer", access) } };
        Assert.Equal(System.Net.HttpStatusCode.OK, (await Client().SendAsync(Request())).StatusCode);

        _profiles.Active = false;

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(Request())).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-007")]
    [Trait("AS", "AS-OID-10")]
    public async Task A_disabled_application_cannot_refresh_or_introspect()
    {
        var (access, refresh) = await WebTokensAsync();
        _apps.Disabled.Add("web-app");

        var response = await RefreshAsync(Client(), refresh, "web-app", "web-secret");
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal("invalid_client", (await JsonAsync(response)).GetProperty("error").GetString());
        Assert.False((await PostAsync(Client(), "/connect/introspect", access, "web-app", "web-secret")).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-007")]
    [Trait("AS", "AS-OID-10")]
    public async Task Disabling_an_application_revokes_its_tokens_at_once_and_only_its_own()
    {
        var (access, refresh) = await WebTokensAsync();
        var (otherAccess, _) = await WebTokensAsync();
        HttpRequestMessage Userinfo(string token) => new(HttpMethod.Get, "/connect/userinfo") { Headers = { Authorization = new("Bearer", token) } };
        Assert.Equal(System.Net.HttpStatusCode.OK, (await Client().SendAsync(Userinfo(access))).StatusCode);

        var revoked = await Client().PostAsync("/test/revoke-client/web-app", null);
        Assert.True((await JsonAsync(revoked)).GetInt32() >= 2);

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(Userinfo(access))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(Userinfo(otherAccess))).StatusCode);
        Assert.False((await RefreshAsync(Client(), refresh, "web-app", "web-secret")).IsSuccessStatusCode);

        // Another client's tokens are untouched.
        var spaRefresh = await RefreshTokenAsync();
        Assert.Equal(0, (await JsonAsync(await Client().PostAsync("/test/revoke-client/unknown-app", null))).GetInt32());
        Assert.True((await RefreshAsync(Client(), spaRefresh)).IsSuccessStatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-007")]
    [Trait("AS", "AS-OID-10")]
    public async Task Revoking_the_tokens_of_a_user_stops_their_access_and_refresh_tokens()
    {
        var (access, refresh) = await WebTokensAsync();
        var spaRefresh = await RefreshTokenAsync();
        HttpRequestMessage Userinfo() => new(HttpMethod.Get, "/connect/userinfo") { Headers = { Authorization = new("Bearer", access) } };
        Assert.Equal(System.Net.HttpStatusCode.OK, (await Client().SendAsync(Userinfo())).StatusCode);

        Assert.True((await JsonAsync(await Client().PostAsync("/test/revoke-user", null))).GetInt32() >= 2);

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(Userinfo())).StatusCode);
        Assert.False((await RefreshAsync(Client(), refresh, "web-app", "web-secret")).IsSuccessStatusCode);
        Assert.False((await RefreshAsync(Client(), spaRefresh)).IsSuccessStatusCode);
    }

    // AS-APP-14 (gap G-15): spa-app is first-party, allows the admin scope as stored, and a signed-in person is sent to it. It must not get a code.
    [Theory]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-14")]
    [InlineData("")]
    [InlineData("&prompt=none")]
    [InlineData("&prompt=login")]
    public async Task Another_application_gets_no_code_for_the_admin_scope_even_with_a_live_session(string extra)
    {
        var response = await GetAsync(Client(), AuthorizeUrl(scope: "openid admin", challenge: Pkce().Challenge, extra: extra), withSession: true);

        Assert.Equal("invalid_scope", await ErrorOf(response));
        Assert.True(response.Headers.Location is null || Query(response.Headers.Location)["code"] is null);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-14")]
    public async Task A_code_or_refresh_token_with_the_admin_scope_is_not_exchanged_once_the_client_may_not_act_as_administrator()
    {
        var refresh = await RefreshTokenAsync("web-app", "openid admin offline_access", "web-secret");
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, "web-app", "openid admin");

        _apps.WebAppMayActAsAdministrator = false;
        var fromCode = await ExchangeAsync(Client(), code, verifier, "web-app", "https://web.example.com/cb", "web-secret");
        var fromRefresh = await RefreshAsync(Client(), refresh, "web-app", "web-secret");

        Assert.Equal("invalid_grant", await ErrorOf(fromCode));
        Assert.Equal("invalid_grant", await ErrorOf(fromRefresh));
    }

    private async Task<string> AdminTokenAsync(string scope = "openid admin")
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, "web-app", scope);
        var body = await JsonAsync(await ExchangeAsync(Client(), code, verifier, "web-app", "https://web.example.com/cb", "web-secret"));
        return body.GetProperty("access_token").GetString()!;
    }

    private static HttpRequestMessage Ping(string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/admin/v1/ping");
        if (token is not null) { request.Headers.Authorization = new("Bearer", token); }
        return request;
    }

    [Fact]
    [Trait("FR", "FR-API-002")]
    [Trait("AS", "AS-API-02")]
    public async Task An_integration_client_with_the_admin_scope_calls_the_admin_api_as_a_client_and_never_passes_step_up()
    {
        async Task<string> TokenAsync(string scope)
        {
            var response = await Client().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = "ops-bot",
                ["client_secret"] = "bot-secret",
                ["scope"] = scope,
            }));
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("access_token").GetString()!;
        }

        var ok = await Client().SendAsync(Ping(await TokenAsync("admin")));
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);
        var body = JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement;
        Assert.True(body.GetProperty("client").GetBoolean());
        Assert.Equal(Apps.BotApplication, body.GetProperty("user").GetGuid());
        Assert.False(body.GetProperty("stepUp").GetBoolean());

        // Without the admin scope the token has no audience for this API: the API does not exist for it.
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client().SendAsync(Ping(await TokenAsync("orders.read")))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-API-002")]
    [Trait("AS", "AS-API-02")]
    public async Task The_admin_api_needs_a_valid_bearer_token_of_this_organization()
    {
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(Ping(null))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(Ping("not-a-token"))).StatusCode);

        var token = await AdminTokenAsync();
        var ok = await Client().SendAsync(Ping(token));
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(User.ToString(), (await JsonAsync(ok)).GetProperty("user").GetString());

        // The same token on another organization's host is not valid there.
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client("b").SendAsync(Ping(token))).StatusCode);

        // A revoked token stops working at once.
        await PostAsync(Client(), "/connect/revoke", token, "web-app", "web-secret");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(Ping(token))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-API-002")]
    [Trait("AS", "AS-API-02")]
    public async Task A_token_without_the_admin_scope_gets_no_admin_api()
    {
        var token = await AdminTokenAsync("openid profile");

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client().SendAsync(Ping(token))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-API-002")]
    public async Task Step_up_needs_a_second_factor_within_300_seconds()
    {
        async Task<bool> StepUpAsync() => (await JsonAsync(await Client().SendAsync(Ping(await AdminTokenAsync())))).GetProperty("stepUp").GetBoolean();

        Assert.False(await StepUpAsync());

        _sessions.Amr = ["pwd", "otp", "mfa"];
        Assert.True(await StepUpAsync());

        _sessions.AuthTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        Assert.False(await StepUpAsync());
    }

    // ----- end-session (FR-OID-003, FR-AUT-004) -----

    private async Task<string> IdTokenAsync()
    {
        var (verifier, challenge) = Pkce();
        var body = await JsonAsync(await ExchangeAsync(Client(), await CodeAsync(challenge), verifier));
        return body.GetProperty("id_token").GetString()!;
    }

    private static string LogoutUrl(string? hint, string? redirect = null, string? state = null) =>
        "/connect/logout?" + string.Join('&', new[]
        {
            hint is null ? null : $"id_token_hint={Uri.EscapeDataString(hint)}&client_id=spa-app",
            redirect is null ? null : $"post_logout_redirect_uri={Uri.EscapeDataString(redirect)}",
            state is null ? null : $"state={state}",
        }.Where(p => p is not null));

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-AUT-05")]
    public async Task End_session_with_an_id_token_hint_ends_the_session_and_returns_to_the_registered_uri()
    {
        var hint = await IdTokenAsync();
        _sessions.Revoked.Clear();

        var response = await GetAsync(Client(), LogoutUrl(hint, PostLogout, "st-1"), withSession: true);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(PostLogout, Abs(response.Headers.Location!).ToString(), StringComparison.Ordinal);
        Assert.Equal("st-1", Query(response.Headers.Location!)["state"]);
        Assert.Equal([(OrgA, SessionToken)], _sessions.Revoked);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-synvro_session=;", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    public async Task End_session_without_a_redirect_uri_ends_the_session_and_shows_a_page()
    {
        var hint = await IdTokenAsync();
        _sessions.Revoked.Clear();

        var response = await GetAsync(Client(), LogoutUrl(hint), withSession: true);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Single(_sessions.Revoked);
    }

    [Theory]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-08")]
    [InlineData("https://spa.example.com/bye/")]
    [InlineData("https://SPA.example.com/bye")]
    [InlineData("https://evil.example.com/bye")]
    [InlineData("https://spa.example.com/cb")]
    public async Task End_session_refuses_a_post_logout_uri_that_is_not_registered_exactly_and_ends_nothing(string redirect)
    {
        var hint = await IdTokenAsync();
        _sessions.Revoked.Clear();

        var response = await GetAsync(Client(), LogoutUrl(hint, redirect), withSession: true);

        Assert.NotEqual(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Empty(_sessions.Revoked);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    public async Task End_session_without_an_id_token_hint_ends_nothing()
    {
        _sessions.Revoked.Clear();

        var response = await GetAsync(Client(), LogoutUrl(null, PostLogout), withSession: true);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_sessions.Revoked);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    public async Task End_session_refuses_an_id_token_hint_that_is_not_ours()
    {
        _sessions.Revoked.Clear();

        var response = await GetAsync(Client(), LogoutUrl("eyJhbGciOiJub25lIn0.e30.", PostLogout), withSession: true);

        Assert.NotEqual(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.Empty(_sessions.Revoked);
    }

    [Fact]
    [Trait("FR", "FR-OID-007")]
    [Trait("AS", "AS-AUT-05")]
    public async Task End_session_revokes_the_token_families_of_that_session()
    {
        var (verifier, challenge) = Pkce();
        var body = await JsonAsync(await ExchangeAsync(Client(), await CodeAsync(challenge, scope: "openid offline_access"), verifier));
        var refresh = body.GetProperty("refresh_token").GetString()!;
        var access = body.GetProperty("access_token").GetString()!;
        var hint = body.GetProperty("id_token").GetString()!;

        Assert.Equal(System.Net.HttpStatusCode.OK, (await GetAsync(Client(), LogoutUrl(hint), withSession: true)).StatusCode);

        Assert.False((await RefreshAsync(Client(), refresh)).IsSuccessStatusCode);
        var userinfo = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        userinfo.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client().SendAsync(userinfo)).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-04")]
    public async Task Reuse_of_a_refresh_token_also_ends_the_session_it_was_issued_under()
    {
        var first = await RefreshTokenAsync();
        await RefreshAsync(Client(), first);
        _sessions.RevokedIds.Clear();

        Assert.False((await RefreshAsync(Client(), first)).IsSuccessStatusCode);

        Assert.Equal([SessionId], _sessions.RevokedIds);
    }

    [Fact]
    [Trait("FR", "FR-OID-007")]
    [Trait("AS", "AS-OID-04")]
    public async Task Reuse_of_a_refresh_token_ends_every_token_family_of_that_session()
    {
        _apps.WebAppBackchannelLogoutUri = "https://web.example.com/bcl";
        var (access, other) = await WebTokensAsync(); // another application, signed in under the same session
        var first = await RefreshTokenAsync();
        await RefreshAsync(Client(), first);

        Assert.False((await RefreshAsync(Client(), first)).IsSuccessStatusCode);

        foreach (var token in new[] { access, other })
        {
            var introspected = await JsonAsync(await PostAsync(Client(), "/connect/introspect", token, "web-app", "web-secret"));
            Assert.False(introspected.GetProperty("active").GetBoolean());
        }

        Assert.False((await RefreshAsync(Client(), other, "web-app", "web-secret")).IsSuccessStatusCode);
        await using var connection = new Npgsql.NpgsqlConnection(pg.AdminConnectionString);
        await connection.OpenAsync();
        await using var queued = new Npgsql.NpgsqlCommand("SELECT count(*) FROM protocol.backchannel_logout_deliveries WHERE session_id = @s AND client_id = 'web-app'", connection);
        queued.Parameters.AddWithValue("s", SessionId);
        Assert.Equal(1L, await queued.ExecuteScalarAsync());
    }
}
