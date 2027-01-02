using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Protocol.Infrastructure;
using Synvro.Modules.Consent.Infrastructure;
using Synvro.Modules.Sessions.Api;
using Synvro.Modules.Sessions.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The whole sign-in on the real stack: PostgreSQL, OpenIddict, login page, sessions, users and applications. A browser-like client follows
/// authorize, login, authorize, token (AS-OID-02, AS-AUT-01, AS-AUT-04, AS-AUT-11).
/// </summary>
[Collection("postgres")]
public sealed partial class LoginFlowEndToEndTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();
    private const string Redirect = "https://spa.example.com/cb";
    private const string Password = "correct-horse-battery";
    private static readonly string MfaKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier, IRoleGrantGate
    {
        public Task<Result> CheckAsync(IReadOnlyCollection<string> gained, IReadOnlyCollection<string> lost, CancellationToken ct) => Task.FromResult(Result.Success());

        public Task<Result> CheckUnitAdminAsync(Guid unitId, CancellationToken ct) => Task.FromResult(Result.Success());

        public HashSet<string> Denied { get; } = [];

        public bool SteppedUp { get; set; } = true;

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(!Denied.Contains(permission));

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(SteppedUp);
    }

    private readonly Allow _access = new();

    private sealed class Mail : Synvro.Modules.Notifications.Contracts.INotificationSender
    {
        public System.Collections.Concurrent.ConcurrentQueue<Synvro.Modules.Notifications.Contracts.NotificationRequest> Sent { get; } = new();

        public Task<bool> EnqueueAsync(Synvro.Modules.Notifications.Contracts.NotificationRequest request, CancellationToken cancellationToken)
        {
            Sent.Enqueue(request);
            return Task.FromResult(true);
        }
    }

    private readonly Mail _mail = new();

    /// <summary>Stands in for module 002: these users are active platform administrators of the organization asked about.</summary>
    private sealed class PlatformAdmins : Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource
    {
        public HashSet<(Guid Organization, Guid User)> Active { get; } = [];

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken ct) => Task.FromResult(Active.Contains((organizationId, userRef)) ? "platform-owner" : null);
    }

    private readonly PlatformAdmins _platformAdmins = new();

    /// <summary>Stands in for module 013's directory: nobody is an owner unless a test says so.</summary>
    private sealed class Owners : Synvro.Modules.Authorization.Contracts.IOrganizationOwnerDirectory
    {
        public HashSet<(Guid Organization, Guid User)> Holders { get; } = [];

        public Task<IReadOnlyList<Guid>> UserOwnersAsync(Guid organizationId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>([.. Holders.Where(h => h.Organization == organizationId).Select(h => h.User)]);
    }

    private readonly Owners _owners = new();

    /// <summary>Stands in for module 001: which organizations exist and which are under legal hold.</summary>
    private sealed class Holds : Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationLegalHold
    {
        public HashSet<Guid> Held { get; } = [];

        public Task<bool> IsHeldAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Held.Contains(organizationId));
    }

    private readonly Holds _holds = new();

    private sealed class Organizations : Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationLister
    {
        public Task<IReadOnlyList<Guid>> ListIdsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([OrgA, OrgB]);
    }

    private sealed class Issuers : Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationIssuers
    {
        public Task<Uri?> FindActiveAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<Uri?>(new Uri($"https://{(organizationId == OrgA ? "a" : "b")}.auth.localhost/"));
    }

    /// <summary>A test method with its own descriptor: a PIN that is a possession-free "memorised secret" for the test, stronger than TOTP by capability. Module 009 knows nothing of it.</summary>
    private sealed class PinAuthenticator : IAuthenticator
    {
        public const string Pin = "pin-4711";

        public HashSet<Guid> Enrolled { get; } = [];

        public List<string> Attempts { get; } = [];

        public AuthenticatorDescriptor Descriptor { get; } = new(
            "test_pin",
            FactorType.Knowledge,
            [AuthenticatorRole.Secondary],
            [AuthenticatorCeremony.Verify],
            new AuthenticatorAssurance(PhishingResistant: false, DeviceBound: true, UserVerification: true, Restricted: false),
            ["pin", "mfa"],
            new AuthenticatorLimits(5, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15)),
            new AuthenticatorAuditActions("user.mfa.test_pin.enroll", "user.mfa.test_pin.remove", "user.mfa.test_pin.verify"));

        public bool Recognizes(string? response) => response?.StartsWith("pin-", StringComparison.Ordinal) == true;

        public Task<bool> IsEnrolledAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(Enrolled.Contains(userId));

        public Task<AuthenticatorEnrollment?> BeginEnrollAsync(Guid organizationId, Guid userId, EnrollmentContext context, CancellationToken cancellationToken) =>
            Task.FromResult<AuthenticatorEnrollment?>(null);

        public Task<MfaOutcome> CompleteEnrollAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) => Task.FromResult(MfaOutcome.Success);

        public Task<MfaOutcome> VerifyAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken)
        {
            Attempts.Add(response ?? string.Empty);
            return Task.FromResult(response == Pin ? MfaOutcome.Success : MfaOutcome.Invalid);
        }

        public Task<MfaOutcome> RemoveAsync(Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private readonly PinAuthenticator _pinAuthenticator = new();

    private sealed class RequireMfaFor(params Guid[] organizations) : Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationAuthPolicy
    {
        public Task<bool> IsMfaRequiredAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(organizations.Contains(organizationId));
    }

    /// <summary>Stands in for module 001: self-registration is off unless a test opens it.</summary>
    private sealed class RegistrationPolicy : Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationRegistrationPolicy
    {
        public HashSet<Guid> Open { get; } = [];

        public Task<bool> RequiresApprovalAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<bool> SelfRegistrationAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Open.Contains(organizationId));
    }

    private readonly RegistrationPolicy _registration = new();

    private readonly TestSessionPolicy _sessionPolicy = new();

    private readonly TestPasswordPolicy _passwordPolicy = new();

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddLogging(b => b.AddFilter("Microsoft.AspNetCore", LogLevel.Warning).AddProvider(_logs)); // the web host's own levels (appsettings.json)
                    s.AddRouting();
                    s.AddSynvroCommands();
                    s.AddSynvroPersistence(pg.AppConnectionString);
                    s.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
                    s.AddSingleton<Synvro.Modules.Authorization.Contracts.IOrganizationOwnerDirectory>(_owners);
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationLegalHold>(_holds);
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationLister, Organizations>();
                    s.AddAccountDeletionJob();
                    s.AddSingleton(Synvro.Modules.Protocol.Infrastructure.ProtocolPersonalData.Step);
                    s.AddSingleton(Synvro.Modules.OidcFederation.Infrastructure.FederationPersonalData.Step);
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationIssuers, Issuers>();
                    s.AddSingleton<Synvro.Modules.Protocol.Infrastructure.DeletionLogoutSigner>(); // the signer alone: its schedule would race the tests
                    s.AddSingleton<RegistrationCleanupJob>(); // the job alone: the hourly schedule would race the tests
                    s.AddSingleton(Synvro.Modules.Authorization.Infrastructure.AuthorizationPersonalData.Step);
                    s.AddApplicationsModule(new ClientSecretPepperOptions(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 3)).ToArray())));
                    // Published client key sets are answered by the test, not by the network.
                    s.AddHttpClient(Synvro.Modules.Applications.Infrastructure.HttpClientKeySource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new PublishedKeys(_publishedKeys));
                    s.AddSessionsModule();
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationTokenPolicy>(_tokenPolicy);
                    s.AddSingleton<Synvro.Modules.Authorization.Contracts.IScopePermissionCheck>(_scopeHolders);
                    s.AddSingleton<Synvro.Modules.Notifications.Contracts.INotificationSender>(_mail);
                    s.AddConsentModule();
                    Synvro.Modules.UnitsGroups.Infrastructure.UnitsExtensions.AddUnitsGroupsModule(s);
                    Synvro.Modules.Audit.Infrastructure.AuditExtensions.AddAuditModule(s, new Synvro.Modules.Audit.Infrastructure.AuditAnchorOptions(Path.Combine(Path.GetTempPath(), "synvro-anchors-" + Guid.NewGuid().ToString("N"))));
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationSessionPolicy>(_sessionPolicy);
                    s.AddMfaTotpModule(new MfaSecretKeyOptions(MfaKey));
                    s.AddSingleton<IAuthenticator>(_pinAuthenticator); // a method the sign-in has never heard of (AS-MFA-09)
                    // Signing in OpenBao Transit and codes and refresh tokens encrypted with the Transit-wrapped data key: the whole sign-in runs on module 006.
                    s.AddKeyLifecycleModule(new Synvro.Modules.KeyLifecycle.Infrastructure.OpenBaoOptions { Address = pg.OpenBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true });
                    s.AddTransitSigningKeys();
                    s.AddProtocolModule(new ProtocolOptions(RequireHttps: false));
                    s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                    var allow = _access;
                    s.AddSingleton<IPermissionAuthorizer>(allow);
                    s.AddSingleton<IStepUpVerifier>(allow);
                    s.AddSingleton<IRoleGrantGate>(allow);
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationAuthPolicy>(new RequireMfaFor(OrgB));
                    s.AddSingleton<Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource>(_platformAdmins);
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationRegistrationPolicy>(_registration);
                    s.AddSingleton<ICurrentActor, Admin>();
                    s.AddSynvroHttp(); // the real, per-request correlation context
                    s.AddSingleton<IClock, UtcClock>();
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationPasswordPolicy>(_passwordPolicy);
                    AddFederation(s);
                })
                .Configure(app =>
                {
                    app.UseSynvroHttp();
                    app.Use(async (http, next) =>
                    {
                        var (org, slug) = http.Request.Host.Host switch
                        {
                            "a.auth.localhost" => (OrgA, "a"),
                            "b.auth.localhost" => (OrgB, "b"),
                            _ => (Guid.Empty, string.Empty),
                        };
                        if (org == Guid.Empty)
                        {
                            http.Response.StatusCode = 421;
                            return;
                        }

                        http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), slug, new Uri($"https://{slug}.auth.localhost/")));
                        await next(http);
                    });
                    app.UseRouting();
                    app.UseProtocol();
                    app.UseEndpoints(e =>
                    {
                        e.MapProtocolEndpoints();
                        e.MapAuthFlowsEndpoints();
                        e.MapSessionsApi();
                    });
                }))
            .StartAsync();
    }

    public async Task DisposeAsync()
    {
        // The organizations are shared by every test of this class: a device lock left on would follow the next one.
        await ExecAsync("DELETE FROM sessions.device_policies WHERE organization_id IN (@a, @b)", ("a", OrgA), ("b", OrgB));
        _host.Dispose();
    }

    /// <summary>A minimal browser: one cookie jar, no automatic redirects.</summary>
    private sealed class Browser(IHost host, string organization = "a")
    {
        private readonly Dictionary<string, string> _cookies = [];
        private readonly Uri _base = new($"https://{organization}.auth.localhost");

        /// <summary>Sent as <c>X-Correlation-Id</c> when set.</summary>
        public string? CorrelationId { get; set; }

        public string? Cookie(string name) => _cookies.GetValueOrDefault(name);

        public void SetCookie(string name, string value) => _cookies[name] = value;

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, IEnumerable<KeyValuePair<string, string>>? form = null)
        {
            var request = new HttpRequestMessage(method, url);
            if (form is not null) { request.Content = new FormUrlEncodedContent(form); }
            if (CorrelationId is not null) { request.Headers.Add("X-Correlation-Id", CorrelationId); }
            if (_cookies.Count > 0) { request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}"))); }
            using var client = new HttpClient(host.GetTestServer().CreateHandler()) { BaseAddress = _base };
            var response = await client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
            {
                foreach (var header in set)
                {
                    var pair = header.Split(';')[0];
                    var i = pair.IndexOf('=', StringComparison.Ordinal);
                    var name = pair[..i];
                    var value = pair[(i + 1)..];
                    if (value.Length == 0 || header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)) { _cookies.Remove(name); } else { _cookies[name] = value; }
                }
            }

            return response;
        }

        public Task<HttpResponseMessage> GetAsync(string url) => SendAsync(HttpMethod.Get, url);

        public Task<HttpResponseMessage> PostAsync(string url, Dictionary<string, string> form) => SendAsync(HttpMethod.Post, url, form);

        public async Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> form)
        {
            using var client = new HttpClient(host.GetTestServer().CreateHandler()) { BaseAddress = _base };
            return await client.PostAsync("/connect/token", new FormUrlEncodedContent(form));
        }
    }

    [GeneratedRegex("name=\"csrf\" value=\"([^\"]+)\"")]
    private static partial Regex CsrfField();

    [GeneratedRegex("name=\"return_url\" value=\"([^\"]+)\"")]
    private static partial Regex ReturnField();

    private async Task<string> ScalarAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<Guid> SeedUserAsync(Guid org, string username)
    {
        var id = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name) VALUES (@id, @org, @u, 'Active', 'Ada')", ("id", id), ("org", org), ("u", username));
        await ExecAsync("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm) VALUES (@id, @org, @h, 'pbkdf2-sha256')", ("id", id), ("org", org), ("h", new Pbkdf2PasswordHasher(new Pbkdf2Options(1000)).Hash(Password)));
        return id;
    }

    private async Task<string> CreateSpaAsync(Guid org, params string[] moreScopes)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), "x", new Uri("https://x.auth.localhost/")));
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateApplicationCommand("SPA", "spa", [Redirect], ["openid", "profile", .. moreScopes], null, false, null, FirstParty: true));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return created.Value.Application.ClientId;
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (verifier, Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
    }

    private static string AuthorizeUrl(string clientId, string challenge) =>
        $"/connect/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(Redirect)}&response_type=code&scope=openid%20profile&state=st-1&nonce=nn-1&code_challenge={challenge}&code_challenge_method=S256";

    private static string Param(Uri uri, string name) => System.Web.HttpUtility.ParseQueryString(uri.IsAbsoluteUri ? uri.Query : new Uri(new Uri("https://x"), uri).Query)[name] ?? string.Empty;

    /// <summary>authorize, then the login page, then back to authorize; returns the code.</summary>
    private async Task<(string Code, Browser Browser)> SignInAsync(string clientId, string username, string challenge, Guid? expectUser = null)
    {
        var browser = new Browser(_host);
        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, challenge));
        Assert.True(authorize.StatusCode == System.Net.HttpStatusCode.Redirect, $"{authorize.StatusCode}: {await authorize.Content.ReadAsStringAsync()}");
        Assert.StartsWith("/auth/login", authorize.Headers.Location!.OriginalString, StringComparison.Ordinal);

        var page = await browser.GetAsync(authorize.Headers.Location.OriginalString);
        var html = await page.Content.ReadAsStringAsync();
        var csrf = CsrfField().Match(html).Groups[1].Value;
        var returnUrl = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value);

        var login = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["return_url"] = returnUrl, ["csrf"] = csrf });
        Assert.Equal(System.Net.HttpStatusCode.Redirect, login.StatusCode);
        Assert.NotNull(browser.Cookie("__Host-synvro_session"));

        var back = await browser.GetAsync(login.Headers.Location!.OriginalString);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, back.StatusCode);
        Assert.StartsWith(Redirect, back.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal("st-1", Param(back.Headers.Location, "state"));
        _ = expectUser;
        return (Param(back.Headers.Location, "code"), browser);
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-02")]
    public async Task A_user_signs_in_and_exchanges_the_code_for_tokens_on_the_real_stack()
    {
        var username = "ada-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (verifier, challenge) = Pkce();

        var (code, browser) = await SignInAsync(clientId, username, challenge);

        var token = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect });
        var body = await token.Content.ReadAsStringAsync();
        Assert.True(token.IsSuccessStatusCode, body);

        var json = JsonDocument.Parse(body).RootElement;
        using var jwksClient = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://a.auth.localhost") };
        var jwks = new JsonWebKeySet(await jwksClient.GetStringAsync("/connect/jwks"));
        var id = await new JsonWebTokenHandler().ValidateTokenAsync(json.GetProperty("id_token").GetString()!, new TokenValidationParameters { ValidIssuer = "https://a.auth.localhost/", IssuerSigningKeys = jwks.GetSigningKeys(), ValidAudience = clientId });
        Assert.True(id.IsValid, id.Exception?.Message);
        var idToken = (JsonWebToken)id.SecurityToken;
        Assert.Equal(userId.ToString(), idToken.Subject);
        Assert.Equal("nn-1", idToken.GetClaim("nonce").Value);
        Assert.Contains("pwd", idToken.Claims.Where(c => c.Type == "amr").Select(c => c.Value));

        // The session exists on the server; only its hash is stored.
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL", ("o", OrgA), ("u", userId)));
    }

    // AS-OID-02: single use, enforced by the PostgreSQL store.
    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-02")]
    public async Task A_code_works_once_and_the_second_redemption_is_refused()
    {
        var username = "bob-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (verifier, challenge) = Pkce();
        var (code, browser) = await SignInAsync(clientId, username, challenge);
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect };

        Assert.True((await browser.TokenAsync(form)).IsSuccessStatusCode);
        var second = await browser.TokenAsync(form);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Contains("invalid_grant", await second.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // AS-AUT-04: with the session cookie, prompt=none issues a code silently; a different browser (no cookie) gets login_required.
    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-04")]
    public async Task Single_sign_on_gives_a_second_code_silently_and_only_to_the_browser_with_the_session()
    {
        var username = "cy-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (_, browser) = await SignInAsync(clientId, username, Pkce().Challenge);

        var silent = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge) + "&prompt=none");
        Assert.False(string.IsNullOrEmpty(Param(silent.Headers.Location!, "code")));

        var stranger = await new Browser(_host).GetAsync(AuthorizeUrl(clientId, Pkce().Challenge) + "&prompt=none");
        Assert.Equal("login_required", Param(stranger.Headers.Location!, "error"));
    }

    // AS-AUT-01 on the real stack: unknown user and wrong password give the same response; no session is created.
    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("AS", "AS-AUT-01")]
    public async Task A_failed_login_creates_no_session_and_looks_the_same_for_unknown_and_wrong()
    {
        var username = "dee-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);

        async Task<(System.Net.HttpStatusCode Status, string Message, bool Session)> TryAsync(string user)
        {
            var browser = new Browser(_host);
            var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
            var html = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
            var response = await browser.PostAsync("/auth/login", new Dictionary<string, string>
            {
                ["username"] = user,
                ["password"] = "wrong-password-123",
                ["return_url"] = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value),
                ["csrf"] = CsrfField().Match(html).Groups[1].Value,
            });
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, Regex.Match(text, "<p class=\"error\"[^>]*>([^<]+)</p>").Groups[1].Value, browser.Cookie("__Host-synvro_session") is not null);
        }

        var wrong = await TryAsync(username);
        var unknown = await TryAsync("nobody-" + Guid.NewGuid().ToString("N")[..8]);

        Assert.Equal(unknown, wrong);
        Assert.Equal(System.Net.HttpStatusCode.OK, wrong.Status);
        Assert.False(wrong.Session);
    }

    // AS-USR-21: the sign-in page offers registration only where the organization allows it. This host has no mailer: signing in must not need one.
    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-21")]
    public async Task The_sign_in_page_links_to_registration_only_where_the_organization_allows_it()
    {
        var clientId = await CreateSpaAsync(OrgA);

        async Task<string> LoginPageAsync()
        {
            var browser = new Browser(_host);
            var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
            var page = await browser.GetAsync(authorize.Headers.Location!.OriginalString);
            Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
            return await page.Content.ReadAsStringAsync();
        }

        Assert.DoesNotContain("/auth/register", await LoginPageAsync());

        _registration.Open.Add(OrgA);

        Assert.Contains("<a href=\"/auth/register\">Create an account</a>", await LoginPageAsync());
    }

    // AS-APP-15: every admin role needs MFA, so every sign-in through an admin sign-in client does, even for a stored client without the requirement.
    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-15")]
    public async Task Signing_in_through_the_admin_sign_in_client_always_needs_a_second_factor()
    {
        var username = "adm-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var client = await _host.Services.GetRequiredService<Synvro.Modules.Applications.Contracts.IAdminSignInClientPort>().EnsureAsync(OrgA, [Redirect], default);
        await using (var connection = await pg.Migrator.OpenConnectionAsync())
        {
            await using var cmd = new Npgsql.NpgsqlCommand("UPDATE apps.applications SET mfa_required = false WHERE id = @id", connection);
            cmd.Parameters.AddWithValue("id", client.ApplicationId);
            await cmd.ExecuteNonQueryAsync();
        }

        var browser = new Browser(_host);
        var authorize = await browser.GetAsync(AuthorizeUrl(client.ClientId, Pkce().Challenge));
        var html = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var login = await browser.PostAsync("/auth/login", new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = Password,
            ["return_url"] = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value),
            ["csrf"] = CsrfField().Match(html).Groups[1].Value,
        });

        Assert.Equal(System.Net.HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("Set up two-step verification", await login.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
    }

    // AS-AUT-11: logging in again replaces the session.
    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("AS", "AS-AUT-11")]
    public async Task A_second_login_in_the_same_browser_revokes_the_first_session()
    {
        var username = "eve-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (_, browser) = await SignInAsync(clientId, username, Pkce().Challenge);
        var first = browser.Cookie("__Host-synvro_session");

        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge) + "&prompt=login");
        var page = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var login = await browser.PostAsync("/auth/login", new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = Password,
            ["return_url"] = System.Net.WebUtility.HtmlDecode(ReturnField().Match(page).Groups[1].Value),
            ["csrf"] = CsrfField().Match(page).Groups[1].Value,
        });

        Assert.Equal(System.Net.HttpStatusCode.Redirect, login.StatusCode);
        Assert.NotEqual(first, browser.Cookie("__Host-synvro_session"));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL", ("o", OrgA), ("u", userId)));
    }

    // AS-SES-18, AS-SES-19: on the real session, token and application stores.
    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-18")]
    [Trait("AS", "AS-SES-19")]
    public async Task A_shortened_session_lifetime_ends_single_sign_on_and_offline_access_even_after_a_new_sign_in_in_the_browser()
    {
        var username = "sol-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA, "offline_access");
        var (verifier, challenge) = Pkce();
        var browser = new Browser(_host);
        var offline = AuthorizeUrl(clientId, challenge).Replace("openid%20profile", "openid%20offline_access", StringComparison.Ordinal);

        async Task<HttpResponseMessage> LogInAsync(string authorizeUrl)
        {
            var authorize = await browser.GetAsync(authorizeUrl);
            var page = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
            var login = await browser.PostAsync("/auth/login", new Dictionary<string, string>
            {
                ["username"] = username,
                ["password"] = Password,
                ["return_url"] = System.Net.WebUtility.HtmlDecode(ReturnField().Match(page).Groups[1].Value),
                ["csrf"] = CsrfField().Match(page).Groups[1].Value,
            });
            return await browser.GetAsync(login.Headers.Location!.OriginalString);
        }

        var back = await LogInAsync(offline);
        var token = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = Param(back.Headers.Location!, "code"), ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect });
        Assert.Equal(System.Net.HttpStatusCode.OK, token.StatusCode);
        var refresh = JsonDocument.Parse(await token.Content.ReadAsStringAsync()).RootElement.GetProperty("refresh_token").GetString()!;

        async Task<HttpResponseMessage> RefreshAsync()
        {
            var response = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId });
            if (response.IsSuccessStatusCode)
            {
                refresh = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("refresh_token").GetString()!;
            }

            return response;
        }

        // A new sign-in in the same browser replaces the session; the tokens of the replaced one keep working inside its lifetime.
        await LogInAsync(offline + "&prompt=login");
        Assert.Equal(System.Net.HttpStatusCode.OK, (await RefreshAsync()).StatusCode);
        Assert.Equal(string.Empty, Param((await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge) + "&prompt=none")).Headers.Location!, "error"));

        _sessionPolicy.Lifetime = TimeSpan.FromMilliseconds(1); // the administrator shortens it; both sessions are older than that

        var refused = await RefreshAsync();
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("invalid_grant", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("login_required", Param((await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge) + "&prompt=none")).Headers.Location!, "error"));
    }

    // Logout ends the session on the server.
    [Fact]
    [Trait("FR", "FR-AUT-004")]
    public async Task Logout_ends_the_session_so_silent_authentication_stops_working()
    {
        var username = "fay-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (_, browser) = await SignInAsync(clientId, username, Pkce().Challenge);
        var page = await (await browser.GetAsync("/auth/login?return_url=" + Uri.EscapeDataString("/connect/authorize?client_id=x"))).Content.ReadAsStringAsync();

        var logout = await browser.PostAsync("/auth/logout", new Dictionary<string, string> { ["csrf"] = CsrfField().Match(page).Groups[1].Value });

        Assert.Equal(System.Net.HttpStatusCode.Redirect, logout.StatusCode);
        var after = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge) + "&prompt=none");
        Assert.Equal("login_required", Param(after.Headers.Location!, "error"));
    }

    // AS-AUT-05: the logout of the login page also ends the token families created under the session.
    [Fact]
    [Trait("FR", "FR-AUT-004")]
    [Trait("AS", "AS-AUT-05")]
    public async Task Logout_revokes_the_token_families_of_the_session()
    {
        var username = "hal-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (_, browser) = await SignInAsync(clientId, username, Pkce().Challenge);
        const string Valid = "SELECT count(*) FROM protocol.oidc_authorizations WHERE organization_id = @o AND subject = @s AND status = 'valid'";
        Assert.Equal("1", await ScalarAsync(Valid, ("o", OrgA), ("s", userId.ToString())));
        var page = await (await browser.GetAsync("/auth/login?return_url=" + Uri.EscapeDataString("/connect/authorize?client_id=x"))).Content.ReadAsStringAsync();

        await browser.PostAsync("/auth/logout", new Dictionary<string, string> { ["csrf"] = CsrfField().Match(page).Groups[1].Value });

        Assert.Equal("0", await ScalarAsync(Valid, ("o", OrgA), ("s", userId.ToString())));
    }

    /// <summary>
    /// What an open Console session can still do after the person is cut off: the BFF holds an access token, and the admin API validates it like userinfo does, against the token store. So both
    /// ways of cutting someone off (suspending the user, which revokes their tokens, and signing out) must make a token that was already issued useless at once, not when it expires.
    /// </summary>
    [Theory]
    [Trait("FR", "FR-CON-001")]
    [Trait("FR", "FR-OID-003")]
    [InlineData("user-tokens-revoked")]
    [InlineData("signed-out")]
    public async Task An_access_token_already_issued_stops_working_at_once(string how)
    {
        var username = "cut-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (verifier, challenge) = Pkce();
        var (code, browser) = await SignInAsync(clientId, username, challenge);
        var token = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect });
        var access = JsonDocument.Parse(await token.Content.ReadAsStringAsync()).RootElement.GetProperty("access_token").GetString()!;
        using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://a.auth.localhost") };

        async Task<System.Net.HttpStatusCode> CallAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
            return (await client.SendAsync(request)).StatusCode;
        }

        Assert.Equal(System.Net.HttpStatusCode.OK, await CallAsync());

        if (how == "signed-out")
        {
            var page = await (await browser.GetAsync("/auth/login?return_url=" + Uri.EscapeDataString("/connect/authorize?client_id=x"))).Content.ReadAsStringAsync();
            await browser.PostAsync("/auth/logout", new Dictionary<string, string> { ["csrf"] = CsrfField().Match(page).Groups[1].Value });
        }
        else
        {
            await using var scope = _host.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "x", new Uri("https://a.auth.localhost/")));
            await scope.ServiceProvider.GetRequiredService<Synvro.Modules.Protocol.Contracts.IUserTokenRevoker>().RevokeForUserAsync(OrgA, userId, default);
        }

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, await CallAsync());
    }

    // Constitution I: a user of organization A cannot sign in at organization B.
    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("Category", "Isolation")]
    public async Task A_user_of_one_organization_cannot_sign_in_at_another()
    {
        var username = "gus-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var clientIdB = await CreateSpaAsync(OrgB);
        var browser = new Browser(_host, "b");
        var authorize = await browser.GetAsync(AuthorizeUrl(clientIdB, Pkce().Challenge));
        var html = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();

        var login = await browser.PostAsync("/auth/login", new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = Password,
            ["return_url"] = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value),
            ["csrf"] = CsrfField().Match(html).Groups[1].Value,
        });

        Assert.Equal(System.Net.HttpStatusCode.OK, login.StatusCode);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
    }

    private async Task<byte[]> EnrolTotpAsync(Guid org, Guid user)
    {
        var mfa = _host.Services.GetRequiredService<IMfaService>();
        Assert.NotNull(await mfa.BeginTotpEnrollmentAsync(org, user, "Acme", "ada", default));
        var factor = (await new PostgresTotpStore(pg.App).FindAsync(org, user, default))!;
        var context = new byte[32];
        org.TryWriteBytes(context.AsSpan(0, 16));
        user.TryWriteBytes(context.AsSpan(16, 16));
        var secret = new AesGcmSecretProtector(new MfaSecretKeyOptions(MfaKey)).Unprotect(factor.SecretCipher, context);
        Assert.Equal(MfaOutcome.Success, await mfa.ConfirmTotpEnrollmentAsync(org, user, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)), default));
        return secret;
    }

    /// <summary>authorize, then the password step; returns the browser and the page the password produced.</summary>
    private async Task<(Browser Browser, HttpResponseMessage Response, string Html, string ReturnUrl)> PasswordStepAsync(string clientId, string username, string challenge)
    {
        var browser = new Browser(_host);
        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, challenge));
        var html = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var returnUrl = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value);
        var response = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(html).Groups[1].Value });
        return (browser, response, await response.Content.ReadAsStringAsync(), returnUrl);
    }

    private static Task<HttpResponseMessage> SubmitCodeAsync(Browser browser, string html, string returnUrl, string code) =>
        browser.PostAsync("/auth/login/mfa", new Dictionary<string, string> { ["code"] = code, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(html).Groups[1].Value });

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    [Trait("FR", "FR-AUT-001")]
    public async Task A_user_with_an_authenticator_has_no_session_after_the_password_and_gets_one_with_the_code()
    {
        var username = "mfa-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var secret = await EnrolTotpAsync(OrgA, userId);
        var clientId = await CreateSpaAsync(OrgA);
        var (verifier, challenge) = Pkce();

        var (browser, response, html, returnUrl) = await PasswordStepAsync(clientId, username, challenge);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Verify your sign-in", html, StringComparison.Ordinal);
        Assert.NotNull(browser.Cookie("__Host-synvro_mfa"));
        Assert.Null(browser.Cookie("__Host-synvro_session"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));
        // The authorize endpoint still sends this browser to the login.
        Assert.StartsWith("/auth/login", (await browser.GetAsync(AuthorizeUrl(clientId, challenge))).Headers.Location!.OriginalString, StringComparison.Ordinal);

        var wrong = await SubmitCodeAsync(browser, html, returnUrl, "000000");
        var wrongHtml = await wrong.Content.ReadAsStringAsync();
        Assert.Equal(System.Net.HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("The code is incorrect or has expired.", wrongHtml, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));

        // The next step's code is inside the window and newer than the one that confirmed enrolment.
        var right = await SubmitCodeAsync(browser, wrongHtml, returnUrl, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1));
        Assert.Equal(System.Net.HttpStatusCode.Redirect, right.StatusCode);
        Assert.NotNull(browser.Cookie("__Host-synvro_session"));
        Assert.Null(browser.Cookie("__Host-synvro_mfa"));
        Assert.Equal("pwd,otp,mfa", await ScalarAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));

        var back = await browser.GetAsync(right.Headers.Location!.OriginalString);
        var token = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = Param(back.Headers.Location!, "code"), ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect });
        var body = await token.Content.ReadAsStringAsync();
        Assert.True(token.IsSuccessStatusCode, body);
        var idToken = new JsonWebToken(JsonDocument.Parse(body).RootElement.GetProperty("id_token").GetString()!);
        Assert.Equal(["mfa", "otp", "pwd"], idToken.Claims.Where(c => c.Type == "amr").Select(c => c.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-MFA-008")]
    [Trait("AS", "AS-MFA-09")]
    public async Task A_method_the_sign_in_has_never_heard_of_is_challenged_and_emits_its_declared_amr()
    {
        var username = "pin-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        _pinAuthenticator.Enrolled.Add(userId); // enrolled in the test method only: no TOTP, no recovery codes
        var clientId = await CreateSpaAsync(OrgA);
        var (_, challenge) = Pkce();

        var (browser, response, html, returnUrl) = await PasswordStepAsync(clientId, username, challenge);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Verify your sign-in", html, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));

        var wrong = await SubmitCodeAsync(browser, html, returnUrl, "pin-0000");
        var wrongHtml = await wrong.Content.ReadAsStringAsync();
        Assert.Contains("The code is incorrect or has expired.", wrongHtml, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));

        // A six-digit code is no PIN: it is not counted against the PIN method.
        var digits = await SubmitCodeAsync(browser, wrongHtml, returnUrl, "123456");
        var digitsHtml = await digits.Content.ReadAsStringAsync();
        Assert.Contains("The code is incorrect or has expired.", digitsHtml, StringComparison.Ordinal);
        Assert.Equal(["pin-0000"], _pinAuthenticator.Attempts);

        var right = await SubmitCodeAsync(browser, digitsHtml, returnUrl, PinAuthenticator.Pin);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, right.StatusCode);
        Assert.Null(browser.Cookie("__Host-synvro_mfa"));
        Assert.Equal("pwd,pin,mfa", await ScalarAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));

        // The challenge is used up (and the page's CSRF value with it): the same page cannot sign in again.
        var again = await SubmitCodeAsync(browser, digitsHtml, returnUrl, PinAuthenticator.Pin);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task A_recovery_code_signs_in_once_and_records_mfa_only()
    {
        var username = "rec-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        await EnrolTotpAsync(OrgA, userId);
        var codes = (await _host.Services.GetRequiredService<IMfaService>().RegenerateRecoveryCodesAsync(OrgA, userId, default))!;
        var clientId = await CreateSpaAsync(OrgA);

        var (browser, _, html, returnUrl) = await PasswordStepAsync(clientId, username, Pkce().Challenge);
        var done = await SubmitCodeAsync(browser, html, returnUrl, codes[0].ToLowerInvariant());

        Assert.Equal(System.Net.HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal("pwd,mfa", await ScalarAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));

        // The same code does not work a second time, in a new sign-in.
        var (second, _, html2, return2) = await PasswordStepAsync(clientId, username, Pkce().Challenge);
        var again = await SubmitCodeAsync(second, html2, return2, codes[0]);
        Assert.Equal(System.Net.HttpStatusCode.OK, again.StatusCode);
        Assert.Null(second.Cookie("__Host-synvro_session"));
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("FR", "FR-FND-004")]
    [Trait("AS", "AS-MFA-04")]
    public async Task The_audit_record_and_event_of_a_recovery_code_sign_in_carry_the_requests_correlation_id()
    {
        var username = "corr-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        await EnrolTotpAsync(OrgA, userId);
        IReadOnlyList<string> codes;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            codes = (await scope.ServiceProvider.GetRequiredService<IMfaService>().RegenerateRecoveryCodesAsync(OrgA, userId, default))!;
        }

        var clientId = await CreateSpaAsync(OrgA);
        var (browser, _, html, returnUrl) = await PasswordStepAsync(clientId, username, Pkce().Challenge);
        var correlationId = "trace-" + Guid.NewGuid().ToString("N");
        browser.CorrelationId = correlationId; // only the request that presents the code

        var done = await SubmitCodeAsync(browser, html, returnUrl, codes[0]);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal(correlationId, Assert.Single(done.Headers.GetValues("X-Correlation-Id")));
        Assert.Equal(
            $"audit.recorded={correlationId},mfa.recovery_code_used={correlationId}",
            await ScalarAsync(
                "SELECT string_agg(type || '=' || correlation_id, ',' ORDER BY type) FROM core.outbox_messages WHERE organization_id = @o AND (type = 'mfa.recovery_code_used' OR payload->>'action' = 'user.mfa.recovery_code.use') AND payload::text LIKE '%' || @u || '%'",
                ("o", OrgA), ("u", userId.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-06")]
    public async Task A_platform_administrator_without_an_authenticator_gets_no_session_and_must_enrol()
    {
        var username = "padm-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username); // OrgA does not require MFA of its users
        _platformAdmins.Active.Add((OrgA, userId));
        var clientId = await CreateSpaAsync(OrgA);

        var (browser, response, html, _) = await PasswordStepAsync(clientId, username, Pkce().Challenge);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Set up two-step verification", html, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    public async Task The_second_step_without_a_challenge_creates_no_session_and_sends_the_user_back_to_the_password()
    {
        var username = "nochal-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var secret = await EnrolTotpAsync(OrgA, userId);
        var clientId = await CreateSpaAsync(OrgA);
        var (browser, _, html, returnUrl) = await PasswordStepAsync(clientId, username, Pkce().Challenge);

        // A different browser has the correct code and a CSRF pair but never entered the password.
        var other = new Browser(_host);
        var authorize = await other.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
        var loginHtml = await (await other.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var attempt = await SubmitCodeAsync(other, loginHtml, returnUrl, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1));

        Assert.Equal(System.Net.HttpStatusCode.Redirect, attempt.StatusCode);
        Assert.StartsWith("/auth/login", attempt.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Null(other.Cookie("__Host-synvro_session"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));
        _ = (browser, html);
    }

    [Fact]
    [Trait("FR", "FR-MFA-002")]
    [Trait("AS", "AS-MFA-03")]
    public async Task Repeated_wrong_codes_in_the_second_step_lock_the_account_and_show_the_same_message()
    {
        var username = "lock-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var secret = await EnrolTotpAsync(OrgA, userId);
        var clientId = await CreateSpaAsync(OrgA);
        var (browser, _, html, returnUrl) = await PasswordStepAsync(clientId, username, Pkce().Challenge);

        for (var i = 0; i < 5; i++)
        {
            var response = await SubmitCodeAsync(browser, html, returnUrl, "000000");
            html = await response.Content.ReadAsStringAsync();
            Assert.Contains("The code is incorrect or has expired.", html, StringComparison.Ordinal);
        }

        // Locked: even the right code fails with the same message and no session appears.
        var locked = await SubmitCodeAsync(browser, html, returnUrl, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1));
        Assert.Contains("The code is incorrect or has expired.", await locked.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task A_user_without_an_authenticator_still_signs_in_with_the_password_alone()
    {
        var username = "plain-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);

        var (browser, response, _, _) = await PasswordStepAsync(clientId, username, Pkce().Challenge);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.NotNull(browser.Cookie("__Host-synvro_session"));
        Assert.Null(browser.Cookie("__Host-synvro_mfa"));
    }

    private static byte[] Base32Decode(string text)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.Where(c => c != ' '))
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. bytes];
    }

    [GeneratedRegex("<code>([^<]+)</code>")]
    private static partial Regex CodeElement();

    private async Task<(Browser Browser, Guid UserId, string Username)> SignedInAsync()
    {
        var username = "acct-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (_, browser) = await SignInAsync(clientId, username, Pkce().Challenge);
        return (browser, userId, username);
    }

    private static Task<HttpResponseMessage> PostSecurityAsync(Browser browser, string path, string html, Dictionary<string, string>? extra = null) =>
        browser.PostAsync("/auth/account/security/" + path, new Dictionary<string, string>(extra ?? []) { ["csrf"] = CsrfField().Match(html).Groups[1].Value });

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-01")]
    public async Task A_signed_in_user_sets_up_an_authenticator_and_receives_ten_recovery_codes_once()
    {
        var (browser, userId, username) = await SignedInAsync();

        var overview = await (await browser.GetAsync("/auth/account/security")).Content.ReadAsStringAsync();
        Assert.Contains("is <strong>off</strong>", overview, StringComparison.Ordinal);

        var setup = await PostSecurityAsync(browser, "enroll", overview);
        var setupHtml = await setup.Content.ReadAsStringAsync();
        Assert.Equal(System.Net.HttpStatusCode.OK, setup.StatusCode);
        Assert.Equal("no-store", setup.Headers.CacheControl?.ToString());
        Assert.Contains("otpauth://totp/a:" + username, System.Net.WebUtility.HtmlDecode(setupHtml), StringComparison.Ordinal);
        var secret = Base32Decode(System.Net.WebUtility.HtmlDecode(CodeElement().Match(setupHtml).Groups[1].Value));
        Assert.Equal(20, secret.Length);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM mfa.totp_factors WHERE organization_id = @o AND user_id = @u AND status = 'Active'", ("o", OrgA), ("u", userId)));

        var wrong = await PostSecurityAsync(browser, "confirm", setupHtml, new() { ["code"] = "000000" });
        var wrongHtml = await wrong.Content.ReadAsStringAsync();
        Assert.Contains("The code is incorrect or has expired.", wrongHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(CodeElement().Match(setupHtml).Groups[1].Value, wrongHtml, StringComparison.Ordinal); // the key is not shown again

        var done = await PostSecurityAsync(browser, "confirm", wrongHtml, new() { ["code"] = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) });
        var doneHtml = await done.Content.ReadAsStringAsync();
        Assert.Contains("Recovery codes", doneHtml, StringComparison.Ordinal);
        var shown = Regex.Matches(doneHtml, "[A-Z2-7]{4}(?:-[A-Z2-7]{4}){3}").Select(m => m.Value).ToList();
        Assert.Equal(10, shown.Distinct().Count());
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM mfa.totp_factors WHERE organization_id = @o AND user_id = @u AND status = 'Active'", ("o", OrgA), ("u", userId)));

        // Shown once: the overview only has the count.
        var after = await (await browser.GetAsync("/auth/account/security")).Content.ReadAsStringAsync();
        Assert.Contains("is <strong>on</strong>", after, StringComparison.Ordinal);
        Assert.Contains("10 unused recovery codes", after, StringComparison.Ordinal);
        Assert.DoesNotContain(shown[0], after, StringComparison.Ordinal);

        // Setting up again does not replace the active authenticator.
        var again = await (await PostSecurityAsync(browser, "enroll", after)).Content.ReadAsStringAsync();
        Assert.Contains("already set up", again, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task Recovery_codes_can_only_be_replaced_by_a_session_that_passed_the_second_step()
    {
        var (browser, userId, _) = await SignedInAsync();
        var mfa = _host.Services.GetRequiredService<IMfaService>();
        await EnrolTotpAsync(OrgA, userId);
        var codes = (await mfa.RegenerateRecoveryCodesAsync(OrgA, userId, default))!;
        var overview = await (await browser.GetAsync("/auth/account/security")).Content.ReadAsStringAsync();

        // This browser signed in with the password only (before the authenticator existed): no "mfa" in its session.
        var refused = await (await PostSecurityAsync(browser, "recovery-codes", overview)).Content.ReadAsStringAsync();

        Assert.Contains("Sign in again with your authenticator", refused, StringComparison.Ordinal);
        Assert.Equal(10, await mfa.RemainingRecoveryCodesAsync(OrgA, userId, default));
        Assert.Equal(MfaOutcome.Success, (await mfa.VerifyRecoveryCodeAsync(OrgA, userId, codes[0], default)));
    }

    [Fact]
    [Trait("FR", "FR-MFA-003")]
    [Trait("AS", "AS-MFA-04")]
    public async Task A_session_with_the_second_step_gets_new_recovery_codes_and_the_old_ones_stop_working()
    {
        var username = "regen-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        await EnrolTotpAsync(OrgA, userId);
        var mfa = _host.Services.GetRequiredService<IMfaService>();
        var old = (await mfa.RegenerateRecoveryCodesAsync(OrgA, userId, default))!;
        var clientId = await CreateSpaAsync(OrgA);
        var (browser, _, html, returnUrl) = await PasswordStepAsync(clientId, username, Pkce().Challenge);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, (await SubmitCodeAsync(browser, html, returnUrl, old[0])).StatusCode);
        var overview = await (await browser.GetAsync("/auth/account/security")).Content.ReadAsStringAsync();
        Assert.Contains("9 unused recovery codes", overview, StringComparison.Ordinal);

        var page = await (await PostSecurityAsync(browser, "recovery-codes", overview)).Content.ReadAsStringAsync();

        var fresh = Regex.Matches(page, "[A-Z2-7]{4}(?:-[A-Z2-7]{4}){3}").Select(m => m.Value).ToList();
        Assert.Equal(10, fresh.Count);
        Assert.Equal(MfaOutcome.Invalid, await mfa.VerifyRecoveryCodeAsync(OrgA, userId, old[1], default));
        Assert.Equal(MfaOutcome.Success, await mfa.VerifyRecoveryCodeAsync(OrgA, userId, fresh[0], default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    [Trait("AS", "AS-MFA-01")]
    public async Task The_security_page_needs_a_session_and_a_csrf_token()
    {
        var anonymous = new Browser(_host);
        var page = await anonymous.GetAsync("/auth/account/security");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, page.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/auth/account/security/enroll", new() { ["csrf"] = "x" })).StatusCode);

        var (browser, userId, _) = await SignedInAsync();
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await browser.PostAsync("/auth/account/security/enroll", new() { ["csrf"] = "forged" })).StatusCode);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM mfa.totp_factors WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));

        // A session of organization A is no session in organization B.
        var token = browser.Cookie("__Host-synvro_session")!;
        using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://b.auth.localhost") };
        var request = new HttpRequestMessage(HttpMethod.Get, "/auth/account/security");
        request.Headers.Add("Cookie", $"__Host-synvro_session={token}");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-06")]
    public async Task Removing_the_authenticator_needs_a_session_with_the_second_step_and_a_current_code()
    {
        var username = "rm-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        await EnrolTotpAsync(OrgA, userId);
        var mfa = _host.Services.GetRequiredService<IMfaService>();
        var codes = (await mfa.RegenerateRecoveryCodesAsync(OrgA, userId, default))!;
        var clientId = await CreateSpaAsync(OrgA);
        var (browser, _, html, returnUrl) = await PasswordStepAsync(clientId, username, Pkce().Challenge);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, (await SubmitCodeAsync(browser, html, returnUrl, codes[0])).StatusCode);
        var overview = await (await browser.GetAsync("/auth/account/security")).Content.ReadAsStringAsync();
        Assert.Contains("Remove authenticator", overview, StringComparison.Ordinal);

        var wrong = await (await PostSecurityAsync(browser, "remove", overview, new() { ["code"] = "000000" })).Content.ReadAsStringAsync();
        Assert.Contains("The code is incorrect or has expired.", wrong, StringComparison.Ordinal);
        Assert.True(await mfa.HasActiveTotpAsync(OrgA, userId, default));

        var done = await (await PostSecurityAsync(browser, "remove", wrong, new() { ["code"] = codes[1] })).Content.ReadAsStringAsync();
        Assert.Contains("The authenticator was removed.", done, StringComparison.Ordinal);
        Assert.False(await mfa.HasActiveTotpAsync(OrgA, userId, default));
        Assert.Contains("is <strong>off</strong>", done, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-06")]
    public async Task A_password_only_session_cannot_remove_the_authenticator_even_with_a_valid_code()
    {
        var (browser, userId, _) = await SignedInAsync(); // signed in before the authenticator existed: no "mfa" in the session
        var secret = await EnrolTotpAsync(OrgA, userId);
        var overview = await (await browser.GetAsync("/auth/account/security")).Content.ReadAsStringAsync();

        var refused = await (await PostSecurityAsync(browser, "remove", overview, new() { ["code"] = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1) })).Content.ReadAsStringAsync();

        Assert.Contains("Sign in again with your authenticator to remove it.", refused, StringComparison.Ordinal);
        Assert.True(await _host.Services.GetRequiredService<IMfaService>().HasActiveTotpAsync(OrgA, userId, default));
    }
}
