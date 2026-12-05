using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.Bff;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Host.Web.Tests;

/// <summary>
/// FR-ACC-002, AS-ACC-02: the Account Portal's backend-for-frontend (spec 018 proposal D1 to D9). The Console's BFF runs beside it in the same host, so that what must never cross between the two
/// can be tried. The real sign-in against the real authorization server is checked on the Compose stack (<c>scripts/compose-account-check.py</c>).
/// </summary>
public sealed class AccountBffTests : IAsyncLifetime, IDisposable
{
    private const string Platform = "platform.example.test";
    private const string HostA = "a.example.test";
    private const string HostB = "b.example.test";
    private static readonly Guid PlatformId = Guid.CreateVersion7();
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private readonly MemoryStore _store = new();
    private readonly TokenEndpoint _tokens = new();
    private readonly Clients _clients = new();
    private IHost _host = null!;
    private string _assets = null!;

    private sealed class MemoryStore : IBffSessionStore
    {
        public ConcurrentDictionary<string, (string Profile, Guid Organization, byte[] Payload, DateTimeOffset Expires)> Rows { get; } = new();

        private static string Key(string profile, byte[] idHash) => profile + ":" + Convert.ToHexString(idHash);

        public Task AddAsync(string profile, Guid organizationId, byte[] idHash, byte[] payload, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            Rows[Key(profile, idHash)] = (profile, organizationId, payload, expiresAt);
            return Task.CompletedTask;
        }

        public Task<byte[]?> FindAsync(string profile, Guid organizationId, byte[] idHash, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult(Rows.TryGetValue(Key(profile, idHash), out var row) && row.Organization == organizationId && row.Expires > now ? row.Payload : null);

        public Task RemoveAsync(string profile, Guid organizationId, byte[] idHash, CancellationToken cancellationToken)
        {
            Rows.TryRemove(Key(profile, idHash), out _);
            return Task.CompletedTask;
        }
    }

    private sealed class Clients : IAccountPortalClients
    {
        public Dictionary<Guid, BffClientCredentials?> Known { get; } = new()
        {
            [OrgA] = new("portal-a", "secret-of-a"),
            [OrgB] = new("portal-b", "secret-of-b"),
        };

        public int Forgotten;

        /// <summary>What the vault holds by now: read once the cached client is forgotten.</summary>
        public BffClientCredentials? Replacement { get; set; }

        public Task<BffClientCredentials?> GetAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(Known.GetValueOrDefault(organizationId));

        public void Forget(Guid organizationId)
        {
            Interlocked.Increment(ref Forgotten);
            Known[organizationId] = Replacement ?? Known.GetValueOrDefault(organizationId);
        }
    }

    private sealed class ConsoleSecret : IBffClientSecret
    {
        public Task<string?> GetAsync(BffTenant tenant, CancellationToken cancellationToken) => Task.FromResult<string?>("the-console-secret");

        public void Forget(BffTenant tenant)
        {
        }
    }

    private sealed class PlatformOnly : IBffOrganization
    {
        public Task<Guid?> IdAsync(CancellationToken cancellationToken) => Task.FromResult<Guid?>(PlatformId);
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    /// <summary>Answers as the token endpoint does: the ID token is for the client that asked, unless the test says otherwise.</summary>
    private sealed class TokenEndpoint : HttpMessageHandler
    {
        public string? Nonce { get; set; }

        public string? Audience { get; set; }

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public List<Dictionary<string, string>> Forms { get; } = [];

        public string? LastHost { get; private set; }

        /// <summary>When set, every other secret is answered as the server answers a wrong one.</summary>
        public string? Accepts { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastHost = request.Headers.Host;
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken)).ToDictionary(p => p.Key, p => p.Value.ToString());
            Forms.Add(form);
            if (Accepts is not null && form["client_secret"] != Accepts)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":\"invalid_client\"}", Encoding.UTF8, "application/json") };
            }

            var issuer = "https://" + LastHost!.Split(':')[0] + "/";
            var claims = BffTestText.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { aud = Audience ?? form["client_id"], nonce = Nonce, iss = issuer, sub = "u1", name = "Ada User" }));
            var body = JsonSerializer.Serialize(new { access_token = "SECRET-ACCESS-" + Forms.Count, id_token = "e30." + claims + ".sig", expires_in = 600 });
            return new HttpResponseMessage(Status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    public async Task InitializeAsync()
    {
        _assets = Directory.CreateTempSubdirectory("synvro-account-").FullName;
        Directory.CreateDirectory(Path.Combine(_assets, "assets"));
        await File.WriteAllTextAsync(Path.Combine(_assets, "index.html"), "<!doctype html><meta name=\"csp-nonce\" content=\"__CSP_NONCE__\"><title>account</title>");
        await File.WriteAllTextAsync(Path.Combine(_assets, "assets", "app-abc.js"), "export {};");
        var key = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());
        // The same key for both: what keeps a sealed session of one profile from opening as the other's must not be the key.
        var account = BffOptions.Create("https://platform.example.test", null, key, "unused");
        var console = BffOptions.Create("https://platform.example.test", null, key, "synvro-admin-console");
        _host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddRateLimiter(_ => { });
                s.AddSynvroHttp();
                s.AddScoped<OrganizationContextAccessor>();
                s.AddScoped<IOrganizationContextAccessor>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddScoped<IOrganizationContextSetter>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddSingleton<IBffOrganization, PlatformOnly>();
                s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                s.AddSynvroBff(console);
                s.AddSynvroAccountBff(account);
                s.AddSingleton<IBffClientSecret>(new ConsoleSecret());
                s.AddSingleton<IAccountPortalClients>(_clients);
                s.AddSingleton<IBffSessionStore>(_store);
                s.AddHttpClient(BffEndpoints.BackchannelClient).ConfigurePrimaryHttpMessageHandler(() => _tokens);
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (http, next) =>
                {
                    var (id, host) = http.Request.Host.Host switch
                    {
                        HostA => (OrgA, HostA),
                        HostB => (OrgB, HostB),
                        _ => (PlatformId, Platform),
                    };
                    http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(id), "o", new Uri("https://" + host + "/")));
                    await next();
                });
                app.UseSynvroAccountAssets(_assets);
                app.UseSynvroBffProxy();
                app.UseSynvroAccountBffProxy();
                app.UseRouting();
                app.UseRateLimiter();
                app.UseEndpoints(e =>
                {
                    e.MapSynvroBff();
                    e.MapSynvroAccountBff();
                    e.Map("/account/v1/{**path}", (HttpContext c) => Results.Json(new
                    {
                        method = c.Request.Method,
                        path = c.Request.Path.Value,
                        authorization = c.Request.Headers.Authorization.ToString(),
                        cookie = c.Request.Headers.Cookie.ToString(),
                        csrf = c.Request.Headers["X-CSRF-Token"].ToString(),
                    }));
                    e.MapGet("/account/v1/ended", () => Results.StatusCode(401));
                    e.Map("/admin/v1/{**path}", () => Results.Json(new { admin = true }));
                });
            })).StartAsync();
    }

    public void Dispose() => _tokens.Dispose();

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        Directory.Delete(_assets, recursive: true);
    }

    private sealed class Browser(HttpClient client, string host)
    {
        public Dictionary<string, string> Cookies { get; } = [];

        public async Task<(HttpResponseMessage Response, string Body)> SendAsync(HttpMethod method, string path, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, new Uri("https://" + host + path));
            if (Cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => c.Key + "=" + c.Value)));
            }

            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
            {
                foreach (var header in set)
                {
                    var pair = header.Split(';')[0].Split('=', 2);
                    if (pair[1].Length == 0)
                    {
                        Cookies.Remove(pair[0]);
                    }
                    else
                    {
                        Cookies[pair[0]] = pair[1];
                    }
                }
            }

            return (response, body);
        }
    }

    private Browser On(string host) => new(_host.GetTestClient(), host);

    private static Dictionary<string, string> Query(HttpResponseMessage response) => QueryHelpers.ParseQuery(response.Headers.Location!.Query).ToDictionary(p => p.Key, p => p.Value.ToString());

    private static string Field(string body, string name) => JsonDocument.Parse(body).RootElement.GetProperty(name).GetString()!;

    private async Task<(Browser Browser, string Csrf)> SignInAsync(string host = HostA)
    {
        var browser = On(host);
        var (start, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/login");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var parameters = Query(start);
        _tokens.Nonce = parameters["nonce"];
        var (back, body) = await browser.SendAsync(HttpMethod.Get, "/account/callback?code=c1&state=" + parameters["state"]);
        Assert.True(back.StatusCode == HttpStatusCode.Redirect, body);
        var (_, user) = await browser.SendAsync(HttpMethod.Get, "/account/bff/user");
        return (browser, Field(user, "csrfToken"));
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task An_organization_signs_in_with_its_own_portal_client_on_its_own_host_and_asks_for_the_account_scope()
    {
        var browser = On(HostB);
        var (start, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/login?returnTo=/account/password");
        var parameters = Query(start);

        Assert.Equal("https://b.example.test/connect/authorize", start.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Equal("portal-b", parameters["client_id"]);
        Assert.Equal("https://b.example.test/account/callback", parameters["redirect_uri"]);
        Assert.Equal("openid profile email account", parameters["scope"]);
        Assert.Equal("S256", parameters["code_challenge_method"]);

        _tokens.Nonce = parameters["nonce"];
        var (back, _) = await browser.SendAsync(HttpMethod.Get, "/account/callback?code=c1&state=" + parameters["state"]);

        Assert.Equal("/account/password", back.Headers.Location!.OriginalString);
        var form = Assert.Single(_tokens.Forms);
        Assert.Equal("portal-b", form["client_id"]);
        Assert.Equal("secret-of-b", form["client_secret"]);
        Assert.Equal("https://b.example.test/account/callback", form["redirect_uri"]);
        Assert.Equal("b.example.test", _tokens.LastHost);
        Assert.Contains("__Host-synvro_account", browser.Cookies.Keys);
        Assert.DoesNotContain("__Host-synvro_console", browser.Cookies.Keys);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task The_platform_organization_has_no_account_portal_and_a_return_to_elsewhere_is_ignored()
    {
        var (response, _) = await On(Platform).SendAsync(HttpMethod.Get, "/account/bff/login");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await On(Platform).SendAsync(HttpMethod.Get, "/account/bff/user")).Response.StatusCode);

        var browser = On(HostA);
        foreach (var returnTo in new[] { "https://evil.example/", "//evil.example", "/console/", "/accountant", "/account/../console/" })
        {
            var (start, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/login?returnTo=" + Uri.EscapeDataString(returnTo));
            var parameters = Query(start);
            _tokens.Nonce = parameters["nonce"];
            var (back, _) = await browser.SendAsync(HttpMethod.Get, "/account/callback?code=c1&state=" + parameters["state"]);
            Assert.Equal("/account/", back.Headers.Location!.OriginalString);
        }
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task Without_a_readable_portal_client_nobody_is_signed_in_and_a_refused_secret_is_read_again()
    {
        _clients.Known[OrgA] = null;
        var browser = On(HostA);

        var (unavailable, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/login");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Empty(browser.Cookies);

        _clients.Known[OrgA] = new("portal-a", "stale");
        var (start, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/login");
        var parameters = Query(start);
        _tokens.Nonce = parameters["nonce"];
        _tokens.Status = HttpStatusCode.Unauthorized;
        var (failed, body) = await browser.SendAsync(HttpMethod.Get, "/account/callback?code=c1&state=" + parameters["state"]);

        Assert.Equal("bff.sign_in_failed", Field(body, "code"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        Assert.Equal(1, _clients.Forgotten);
        Assert.DoesNotContain("stale", body, StringComparison.Ordinal);
        Assert.Empty(_store.Rows);
    }

    [Fact]
    [Trait("FR", "FR-APP-009")]
    [Trait("AS", "AS-APP-21")]
    public async Task A_replaced_portal_secret_is_read_again_within_the_same_sign_in()
    {
        _clients.Replacement = new("portal-a", "new-secret-of-a");
        _tokens.Accepts = "new-secret-of-a";

        await SignInAsync();

        Assert.Equal(["secret-of-a", "new-secret-of-a"], _tokens.Forms.Select(f => f["client_secret"]));
        Assert.Equal(1, _clients.Forgotten);
        Assert.Single(_store.Rows);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task An_id_token_for_another_organizations_client_is_refused()
    {
        _tokens.Audience = "portal-b";
        var browser = On(HostA);
        var (start, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/login");
        var parameters = Query(start);
        _tokens.Nonce = parameters["nonce"];

        var (response, body) = await browser.SendAsync(HttpMethod.Get, "/account/callback?code=c1&state=" + parameters["state"]);

        Assert.Equal("bff.sign_in_failed", Field(body, "code"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(_store.Rows);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task The_proxy_forwards_to_the_account_api_with_the_token_alone_and_asks_for_the_antiforgery_token_on_a_change()
    {
        var (browser, csrf) = await SignInAsync();

        var (read, readBody) = await browser.SendAsync(HttpMethod.Get, "/account/bff/api/anything", ("Authorization", "Bearer forged"), ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("/account/v1/anything", Field(readBody, "path"));
        Assert.Equal("Bearer SECRET-ACCESS-1", Field(readBody, "authorization"));
        Assert.Equal(string.Empty, Field(readBody, "cookie"));
        Assert.Equal("no-store", read.Headers.CacheControl!.ToString());

        var (noToken, noTokenBody) = await browser.SendAsync(HttpMethod.Post, "/account/bff/api/password:change");
        Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
        Assert.Equal("csrf.invalid", Field(noTokenBody, "code"));

        var (changed, changedBody) = await browser.SendAsync(HttpMethod.Post, "/account/bff/api/password:change", ("X-CSRF-Token", csrf));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("/account/v1/password:change", Field(changedBody, "path"));
        Assert.Equal(string.Empty, Field(changedBody, "csrf"));

        foreach (var (name, value) in new[] { ("Origin", "https://evil.example"), ("Sec-Fetch-Site", "cross-site") })
        {
            var (foreign, foreignBody) = await browser.SendAsync(HttpMethod.Post, "/account/bff/api/password:change", ("X-CSRF-Token", csrf), (name, value));
            Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
            Assert.Equal("csrf.invalid", Field(foreignBody, "code"));
        }

        // Nothing but the account API: the bare prefix reaches nothing, and the admin API is not on offer.
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, "/account/bff/api")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, "/account/bff/api/")).Response.StatusCode);
        var (viaAccount, viaAccountBody) = await browser.SendAsync(HttpMethod.Get, "/account/bff/api/users");
        Assert.Equal("/account/v1/users", Field(viaAccountBody, "path"));
        Assert.DoesNotContain("admin", viaAccountBody, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, viaAccount.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task Without_a_session_the_proxy_answers_401_and_a_token_the_api_no_longer_accepts_ends_the_session()
    {
        var (nobody, _) = await On(HostA).SendAsync(HttpMethod.Get, "/account/bff/api/anything");
        Assert.Equal(HttpStatusCode.Unauthorized, nobody.StatusCode);

        var (browser, _) = await SignInAsync();
        Assert.Single(_store.Rows);
        var (ended, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/api/ended");

        Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
        Assert.Empty(_store.Rows);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task A_session_works_only_on_the_host_that_made_it()
    {
        var (browser, _) = await SignInAsync(HostA);
        var cookie = browser.Cookies["__Host-synvro_account"];

        var other = On(HostB);
        other.Cookies["__Host-synvro_account"] = cookie;

        Assert.False(JsonDocument.Parse((await other.SendAsync(HttpMethod.Get, "/account/bff/user")).Body).RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.SendAsync(HttpMethod.Get, "/account/bff/api/anything")).Response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task The_console_and_the_account_portal_never_open_each_others_sessions()
    {
        var (browser, _) = await SignInAsync();
        var cookie = browser.Cookies["__Host-synvro_account"];
        var row = Assert.Single(_store.Rows);
        Assert.Equal("account", row.Value.Profile);

        // The account cookie value presented as the Console's: no row of the Console has it.
        var asConsole = On(HostA);
        asConsole.Cookies["__Host-synvro_console"] = cookie;
        Assert.False(JsonDocument.Parse((await asConsole.SendAsync(HttpMethod.Get, "/bff/user")).Body).RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await asConsole.SendAsync(HttpMethod.Get, "/bff/api/users")).Response.StatusCode);

        // Even a row copied into the Console's profile does not open: what is sealed in it is bound to the account profile.
        _store.Rows["console:" + row.Key.Split(':')[1]] = ("console", row.Value.Organization, row.Value.Payload, row.Value.Expires);
        Assert.False(JsonDocument.Parse((await asConsole.SendAsync(HttpMethod.Get, "/bff/user")).Body).RootElement.GetProperty("authenticated").GetBoolean());

        // And the other way round: the Console's own cookie name means nothing on the account paths.
        var onlyConsole = On(HostA);
        onlyConsole.Cookies["__Host-synvro_console"] = cookie;
        Assert.False(JsonDocument.Parse((await onlyConsole.SendAsync(HttpMethod.Get, "/account/bff/user")).Body).RootElement.GetProperty("authenticated").GetBoolean());
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task Only_the_portal_itself_can_sign_out_and_it_ends_the_session_and_forgets_the_cookie()
    {
        var (browser, _) = await SignInAsync();

        var (foreign, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/logout", ("Sec-Fetch-Site", "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Single(_store.Rows);

        var (own, _) = await browser.SendAsync(HttpMethod.Get, "/account/bff/logout", ("Sec-Fetch-Site", "same-origin"));

        Assert.Equal(HttpStatusCode.Redirect, own.StatusCode);
        Assert.Equal("https://a.example.test/connect/logout", own.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Equal("portal-a", Query(own)["client_id"]);
        Assert.Contains("id_token_hint", Query(own).Keys);
        Assert.Empty(_store.Rows);
        Assert.DoesNotContain("__Host-synvro_account", browser.Cookies.Keys);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task No_token_reaches_the_browser_or_the_store_in_clear()
    {
        var (browser, csrf) = await SignInAsync();
        var (_, user) = await browser.SendAsync(HttpMethod.Get, "/account/bff/user");

        Assert.DoesNotContain("SECRET-ACCESS", user, StringComparison.Ordinal);
        Assert.Equal("Ada User", Field(user, "displayName"));
        Assert.Equal(csrf, Field(user, "csrfToken"));
        Assert.DoesNotContain("SECRET-ACCESS", string.Join(' ', browser.Cookies.Values), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-ACCESS", Encoding.UTF8.GetString(Assert.Single(_store.Rows).Value.Payload), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task The_portal_is_served_under_account_with_the_consoles_policy_and_only_on_an_organizations_host()
    {
        var browser = On(HostA);

        var (page, body) = await browser.SendAsync(HttpMethod.Get, "/account/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = System.Text.RegularExpressions.Regex.Match(body, "content=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEqual("__CSP_NONCE__", nonce);
        Assert.Equal(ConsoleAssets.Policy(nonce), csp);
        Assert.Contains("default-src 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.Equal("no-store", page.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());

        // The app's own paths fall back to the page; a missing file does not.
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "/account/password")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, "/account/missing.js")).Response.StatusCode);
        var (script, _) = await browser.SendAsync(HttpMethod.Get, "/account/assets/app-abc.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("immutable", script.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.SendAsync(HttpMethod.Get, "/account")).Response.StatusCode);

        // The Platform Organization has no portal.
        Assert.Equal(HttpStatusCode.NotFound, (await On(Platform).SendAsync(HttpMethod.Get, "/account/")).Response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    public async Task The_pages_files_never_answer_for_the_callback_the_bff_or_the_api()
    {
        var browser = On(HostA);

        var (callback, callbackBody) = await browser.SendAsync(HttpMethod.Get, "/account/callback");
        Assert.NotEqual("text/html", callback.Content.Headers.ContentType?.MediaType);
        Assert.Contains("bff.sign_in_invalid", callbackBody, StringComparison.Ordinal);
        Assert.Equal("application/json", (await browser.SendAsync(HttpMethod.Get, "/account/bff/user")).Response.Content.Headers.ContentType?.MediaType);
        Assert.NotEqual("text/html", (await browser.SendAsync(HttpMethod.Get, "/account/v1/anything")).Response.Content.Headers.ContentType?.MediaType);
    }
}
