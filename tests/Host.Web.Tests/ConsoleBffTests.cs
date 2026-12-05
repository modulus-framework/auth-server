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
/// FR-CON-001, AS-CON-01 and AS-CON-08: the Console's backend-for-frontend, with a token endpoint the test controls so that every bad answer can be tried. The same pipeline order as the web
/// host. The real sign-in against the real authorization server is checked on the Compose stack (<c>scripts/compose-console-check.py</c>).
/// </summary>
public sealed class ConsoleBffTests : IAsyncLifetime, IDisposable
{
    private const string Origin = "https://console.example.test";
    private const string TenantOrigin = "https://tenant.example.test";
    private const string ClientId = "synvro-admin-console";
    private static readonly Guid Platform = Guid.CreateVersion7();
    private static readonly Guid Tenant = Guid.CreateVersion7();

    private readonly MemoryStore _store = new();
    private readonly TokenEndpoint _tokens = new();
    private readonly Clock _clock = new();
    private IHost _host = null!;
    private string _assets = null!;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MemoryStore : IBffSessionStore
    {
        public ConcurrentDictionary<string, (Guid Organization, byte[] Payload, DateTimeOffset Expires)> Rows { get; } = new();

        // A row belongs to one profile, as in the database.
        private static string Key(string profile, byte[] idHash) => profile + ":" + Convert.ToHexString(idHash);

        public Task AddAsync(string profile, Guid organizationId, byte[] idHash, byte[] payload, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            Rows[Key(profile, idHash)] = (organizationId, payload, expiresAt);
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

    private sealed class TokenEndpoint : HttpMessageHandler
    {
        private int _issued;

        public string? Nonce { get; set; }

        public string Audience { get; set; } = ClientId;

        // The organization's issuer, which need not carry the port the browser uses.
        public string Issuer { get; set; } = "https://issuer.example.test/";

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public Dictionary<string, string> LastForm { get; private set; } = [];

        public string? LastHost { get; private set; }

        /// <summary>When set, every other secret is answered as the server answers a wrong one.</summary>
        public string? Accepts { get; set; }

        public string Refusal { get; set; } = "invalid_client";

        public List<string> Presented { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastHost = request.Headers.Host;
            LastForm = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken)).ToDictionary(p => p.Key, p => p.Value.ToString());
            var number = Interlocked.Increment(ref _issued);
            Presented.Add(LastForm.GetValueOrDefault("client_secret", string.Empty));
            if (Accepts is not null && Presented[^1] != Accepts)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(JsonSerializer.Serialize(new { error = Refusal }), Encoding.UTF8, "application/json") };
            }

            var claims = BffTestText.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { aud = Audience, nonce = Nonce, iss = Issuer, sub = "u1", name = "Ada Admin" }));
            var body = JsonSerializer.Serialize(new { access_token = "SECRET-ACCESS-" + number, id_token = "e30." + claims + ".sig", expires_in = 600 });
            return new HttpResponseMessage(Status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Secrets : IBffClientSecret
    {
        public string? Value { get; set; } = "the-console-secret";

        public int Forgotten;

        /// <summary>What the vault holds by now: read once the cached value is forgotten.</summary>
        public string? Replacement { get; set; }

        public ConcurrentQueue<BffTenant> Asked { get; } = new();

        public Task<string?> GetAsync(BffTenant tenant, CancellationToken cancellationToken)
        {
            Asked.Enqueue(tenant);
            return Task.FromResult(Value);
        }

        public void Forget(BffTenant tenant)
        {
            Interlocked.Increment(ref Forgotten);
            Value = Replacement ?? Value;
        }
    }

    private readonly Secrets _secrets = new();

    private sealed class PlatformOnly : IBffOrganization
    {
        public Task<Guid?> IdAsync(CancellationToken cancellationToken) => Task.FromResult<Guid?>(Platform);
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    public async Task InitializeAsync()
    {
        _assets = Directory.CreateTempSubdirectory("synvro-console-").FullName;
        Directory.CreateDirectory(Path.Combine(_assets, "assets"));
        await File.WriteAllTextAsync(Path.Combine(_assets, "index.html"), "<!doctype html><meta name=\"csp-nonce\" content=\"__CSP_NONCE__\"><title>console</title>");
        await File.WriteAllTextAsync(Path.Combine(_assets, "assets", "app-abc.js"), "export {};");
        var options = BffOptions.Create(Origin, null, Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()), ClientId);
        _host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddRateLimiter(_ => { });
                s.AddSynvroHttp();
                s.AddSingleton<TimeProvider>(_clock);
                s.AddScoped<OrganizationContextAccessor>();
                s.AddScoped<IOrganizationContextAccessor>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddScoped<IOrganizationContextSetter>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddSingleton<IBffOrganization, PlatformOnly>();
                s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                s.AddSynvroBff(options);
                s.AddSingleton<IBffClientSecret>(_secrets);
                s.AddSingleton<IBffSessionStore>(_store);
                s.AddHttpClient(BffEndpoints.BackchannelClient).ConfigurePrimaryHttpMessageHandler(() => _tokens);
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (http, next) =>
                {
                    // As the real resolution does: the organization follows the host (also an alias of it), the issuer is the organization's registered hostname.
                    var tenant = http.Request.Host.Host is "tenant.example.test" or "alias.example.test";
                    http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(
                        new Ctx(new OrganizationId(tenant ? Tenant : Platform), "o", new Uri(tenant ? TenantOrigin + "/" : "https://issuer.example.test/")));
                    await next();
                });
                app.UseSynvroConsoleAssets(_assets);
                app.UseSynvroBffProxy();
                app.UseRouting();
                app.UseRateLimiter();
                app.UseEndpoints(e =>
                {
                    e.MapSynvroBff();
                    e.MapGet("/admin/v1/token-no-longer-valid", () => Results.StatusCode(401));
                    e.Map("/admin/v1/{**path}", (HttpContext c) => Results.Json(new
                    {
                        method = c.Request.Method,
                        path = c.Request.Path.Value,
                        query = c.Request.QueryString.Value,
                        authorization = c.Request.Headers.Authorization.ToString(),
                        cookie = c.Request.Headers.Cookie.ToString(),
                        csrf = c.Request.Headers["X-CSRF-Token"].ToString(),
                    }));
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

    private sealed class Browser(HttpClient client, string origin)
    {
        public Dictionary<string, string> Cookies { get; } = [];

        public List<string> Seen { get; } = [];

        public async Task<(HttpResponseMessage Response, string Body)> SendAsync(HttpMethod method, string path, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, new Uri(origin + path));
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
            Seen.Add(response.Headers.ToString() + body);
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

    private Browser NewBrowser(string origin = Origin) => new(_host.GetTestClient(), origin);

    private async Task<Dictionary<string, string>> StartSignInAsync(Browser browser, string query = "")
    {
        var (response, _) = await browser.SendAsync(HttpMethod.Get, "/bff/login" + query);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var parameters = QueryHelpers.ParseQuery(response.Headers.Location!.Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        _tokens.Nonce = parameters["nonce"];
        return parameters;
    }

    private async Task<(Browser Browser, string Csrf)> SignInAsync(Browser? existing = null)
    {
        var browser = existing ?? NewBrowser();
        var sent = await StartSignInAsync(browser);
        var (response, body) = await browser.SendAsync(HttpMethod.Get, "/bff/callback?code=c1&state=" + sent["state"]);
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, body);
        var (_, user) = await browser.SendAsync(HttpMethod.Get, "/bff/user");
        return (browser, JsonDocument.Parse(user).RootElement.GetProperty("csrfToken").GetString()!);
    }

    private static string Code(string body) => JsonDocument.Parse(body).RootElement.GetProperty("code").GetString()!;

    [Fact]
    [Trait("FR", "FR-CON-001")]
    [Trait("AS", "AS-CON-01")]
    public async Task Sign_in_uses_the_code_flow_with_pkce_and_the_configured_redirect_only()
    {
        var browser = NewBrowser();
        var (response, _) = await browser.SendAsync(HttpMethod.Get, "/bff/login", ("X-Forwarded-Host", "evil.example"));
        var location = response.Headers.Location!;
        var sent = QueryHelpers.ParseQuery(location.Query);

        Assert.StartsWith(Origin + "/connect/authorize?", location.ToString(), StringComparison.Ordinal);
        Assert.Equal("code", sent["response_type"]);
        Assert.Equal(ClientId, sent["client_id"]);
        Assert.Equal(Origin + "/bff/callback", sent["redirect_uri"]);
        Assert.Equal("openid profile admin", sent["scope"]);
        Assert.Equal("S256", sent["code_challenge_method"]);
        Assert.False(sent.ContainsKey("prompt"));
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Host-synvro_console_signin=", cookie, StringComparison.Ordinal);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);

        _tokens.Nonce = sent["nonce"];
        await browser.SendAsync(HttpMethod.Get, "/bff/callback?code=c1&state=" + sent["state"]);
        Assert.Equal("authorization_code", _tokens.LastForm["grant_type"]);
        Assert.Equal(sent["code_challenge"].ToString(), BffTestText.Base64Url(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(_tokens.LastForm["code_verifier"]))));
        Assert.Equal("console.example.test", _tokens.LastHost);
        Assert.Equal("the-console-secret", _tokens.LastForm["client_secret"]);
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    [Trait("AS", "AS-CON-01")]
    public async Task No_token_ever_reaches_the_browser_or_the_store_in_clear_and_the_session_is_a_host_cookie()
    {
        var browser = NewBrowser();
        var sent = await StartSignInAsync(browser);
        var (callback, _) = await browser.SendAsync(HttpMethod.Get, "/bff/callback?code=c1&state=" + sent["state"]);

        var cookie = Assert.Single(callback.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-synvro_console=", StringComparison.Ordinal));
        foreach (var flag in new[] { "secure", "httponly", "samesite=strict", "path=/" })
        {
            Assert.Contains(flag, cookie, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        var (_, user) = await browser.SendAsync(HttpMethod.Get, "/bff/user");
        var root = JsonDocument.Parse(user).RootElement;
        Assert.True(root.GetProperty("authenticated").GetBoolean());
        Assert.Equal("Ada Admin", root.GetProperty("displayName").GetString());
        Assert.Equal(Platform.ToString(), root.GetProperty("organization").GetString());
        Assert.All(browser.Seen, seen => Assert.DoesNotContain("SECRET-ACCESS", seen, StringComparison.Ordinal));
        Assert.All(browser.Seen, seen => Assert.DoesNotContain(".sig", seen, StringComparison.Ordinal));
        var row = Assert.Single(_store.Rows);
        Assert.DoesNotContain("SECRET-ACCESS", Encoding.Latin1.GetString(row.Value.Payload), StringComparison.Ordinal);
        Assert.DoesNotContain(browser.Cookies["__Host-synvro_console"], row.Key, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [Trait("FR", "FR-CON-001")]
    [InlineData("state")]
    [InlineData("other-browser")]
    [InlineData("tampered-cookie")]
    [InlineData("expired")]
    [InlineData("no-code")]
    [InlineData("nonce")]
    [InlineData("audience")]
    [InlineData("issuer")]
    [InlineData("issuer-on-the-console-origin")]
    [InlineData("refused")]
    public async Task A_sign_in_that_does_not_match_creates_no_session(string fault)
    {
        var browser = NewBrowser();
        var sent = await StartSignInAsync(browser);
        var query = "?code=c1&state=" + sent["state"];
        switch (fault)
        {
            case "state": query = "?code=c1&state=another"; break;
            case "other-browser": browser = NewBrowser(); break;
            case "tampered-cookie": browser.Cookies["__Host-synvro_console_signin"] = browser.Cookies["__Host-synvro_console_signin"][..^4] + "AAAA"; break;
            case "expired": _clock.Now = _clock.Now.AddMinutes(11); break;
            case "no-code": query = "?state=" + sent["state"]; break;
            case "nonce": _tokens.Nonce = "another"; break;
            case "audience": _tokens.Audience = "another-client"; break;
            case "issuer": _tokens.Issuer = "https://evil.example/"; break;
            case "issuer-on-the-console-origin": _tokens.Issuer = Origin + "/"; break;
            case "refused": _tokens.Status = HttpStatusCode.BadRequest; break;
        }

        var (response, body) = await browser.SendAsync(HttpMethod.Get, "/bff/callback" + query);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.StartsWith("bff.sign_in", Code(body), StringComparison.Ordinal);
        Assert.Empty(_store.Rows);
        Assert.DoesNotContain("__Host-synvro_console", browser.Cookies.Keys);
    }

    [Fact]
    [Trait("FR", "FR-PLT-002")]
    [Trait("AS", "AS-PLT-21")]
    public async Task Without_its_secret_the_console_does_not_sign_anyone_in_as_a_public_client()
    {
        _secrets.Value = null;
        var browser = NewBrowser();
        var sent = await StartSignInAsync(browser);

        var (response, body) = await browser.SendAsync(HttpMethod.Get, "/bff/callback?code=c1&state=" + sent["state"]);

        Assert.Equal("bff.sign_in_failed", Code(body));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Null(_tokens.LastHost); // nothing was sent to the token endpoint
        Assert.Empty(_store.Rows);
    }

    [Fact]
    [Trait("FR", "FR-PLT-002")]
    public async Task A_refused_secret_is_read_again_at_the_next_sign_in_and_is_shown_nowhere()
    {
        _tokens.Status = HttpStatusCode.Unauthorized;
        var browser = NewBrowser();
        var sent = await StartSignInAsync(browser);

        await browser.SendAsync(HttpMethod.Get, "/bff/callback?code=c1&state=" + sent["state"]);

        Assert.Equal(1, _secrets.Forgotten);
        Assert.All(browser.Seen, seen => Assert.DoesNotContain("the-console-secret", seen, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-APP-009")]
    [Trait("AS", "AS-APP-21")]
    public async Task A_sign_in_with_a_replaced_secret_succeeds_at_the_first_attempt()
    {
        _secrets.Replacement = _tokens.Accepts = "the-new-secret";

        await SignInAsync();

        Assert.Equal(["the-console-secret", "the-new-secret"], _tokens.Presented);
        Assert.Equal(1, _secrets.Forgotten);
        Assert.Single(_store.Rows);
    }

    [Theory]
    [Trait("FR", "FR-APP-009")]
    [Trait("AS", "AS-APP-21")]
    [InlineData("unchanged", 1)]
    [InlineData("still-wrong", 2)]
    [InlineData("other-reason", 1)]
    public async Task A_refused_sign_in_is_repeated_once_at_most_and_only_for_a_changed_secret(string state, int requests)
    {
        _tokens.Accepts = "a-secret-nobody-here-holds";
        if (state != "unchanged")
        {
            _secrets.Replacement = "the-new-secret";
        }

        if (state == "other-reason")
        {
            _tokens.Refusal = "invalid_grant";
        }

        var browser = NewBrowser();
        var sent = await StartSignInAsync(browser);
        var (response, body) = await browser.SendAsync(HttpMethod.Get, "/bff/callback?code=c1&state=" + sent["state"]);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("bff.sign_in_failed", Code(body));
        Assert.Equal(requests, _tokens.Presented.Count);
        Assert.Empty(_store.Rows);
        Assert.All(browser.Seen, seen => Assert.DoesNotContain("the-new-secret", seen, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    public async Task The_proxy_calls_the_admin_api_with_the_token_and_none_of_the_browsers_credentials()
    {
        var (browser, csrf) = await SignInAsync();

        var (response, body) = await browser.SendAsync(HttpMethod.Post, "/bff/api/organizations/abc/users?limit=5", ("X-CSRF-Token", csrf), ("Authorization", "Bearer from-the-browser"), ("Origin", Origin), ("Sec-Fetch-Site", "same-origin"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var seen = JsonDocument.Parse(body).RootElement;
        Assert.Equal("/admin/v1/organizations/abc/users", seen.GetProperty("path").GetString());
        Assert.Equal("?limit=5", seen.GetProperty("query").GetString());
        Assert.Equal("Bearer SECRET-ACCESS-1", seen.GetProperty("authorization").GetString()); // the fake API echoes it; the real one never does
        Assert.Equal(string.Empty, seen.GetProperty("cookie").GetString());
        Assert.Equal(string.Empty, seen.GetProperty("csrf").GetString());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }

    [Theory]
    [Trait("FR", "FR-CON-001")]
    [Trait("AS", "AS-CON-01")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task A_change_without_this_sessions_antiforgery_token_is_refused(string method)
    {
        var (browser, _) = await SignInAsync();
        var (_, othersToken) = await SignInAsync();

        foreach (var headers in new[] { Array.Empty<(string, string)>(), [("X-CSRF-Token", "wrong")], [("X-CSRF-Token", othersToken)] })
        {
            var (response, body) = await browser.SendAsync(new HttpMethod(method), "/bff/api/organizations", headers);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("csrf.invalid", Code(body));
        }
    }

    [Theory]
    [Trait("FR", "FR-CON-001")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Origin", "https://console.example.test.evil.example")]
    [InlineData("Origin", "http://console.example.test")]
    [InlineData("Origin", "null")]
    public async Task A_request_from_elsewhere_is_refused_even_with_the_right_token(string header, string value)
    {
        var (browser, csrf) = await SignInAsync();

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
        {
            var (response, body) = await browser.SendAsync(method, "/bff/api/organizations", ("X-CSRF-Token", csrf), (header, value));

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("csrf.invalid", Code(body));
        }
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    [Trait("AS", "AS-CON-08")]
    public async Task Signing_in_again_changes_the_antiforgery_token_and_ends_the_previous_session()
    {
        var (browser, first) = await SignInAsync();
        var oldCookie = browser.Cookies["__Host-synvro_console"];

        var (_, second) = await SignInAsync(browser);

        Assert.NotEqual(first, second);
        Assert.NotEqual(oldCookie, browser.Cookies["__Host-synvro_console"]);
        var (response, body) = await browser.SendAsync(HttpMethod.Post, "/bff/api/organizations", ("X-CSRF-Token", first));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("csrf.invalid", Code(body));
        var stale = NewBrowser();
        stale.Cookies["__Host-synvro_console"] = oldCookie;
        Assert.Equal(HttpStatusCode.Unauthorized, (await stale.SendAsync(HttpMethod.Get, "/bff/api/organizations")).Response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    public async Task Without_a_session_or_after_it_expires_nothing_reaches_the_api()
    {
        var anonymous = NewBrowser();
        var (response, body) = await anonymous.SendAsync(HttpMethod.Get, "/bff/api/organizations", ("Authorization", "Bearer from-the-browser"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("auth.unauthenticated", Code(body));
        Assert.Equal("""{"authenticated":false}""", (await anonymous.SendAsync(HttpMethod.Get, "/bff/user")).Body);

        var (browser, _) = await SignInAsync();
        _clock.Now = _clock.Now.AddSeconds(601); // the session ends with the access token
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, "/bff/api/organizations")).Response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    public async Task When_the_api_no_longer_accepts_the_token_the_console_session_ends()
    {
        var (browser, _) = await SignInAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, "/bff/api/token-no-longer-valid")).Response.StatusCode);

        Assert.Empty(_store.Rows);
        Assert.Equal("""{"authenticated":false}""", (await browser.SendAsync(HttpMethod.Get, "/bff/user")).Body);
    }

    [Theory]
    [Trait("FR", "FR-CON-001")]
    [InlineData("/bff/login")]
    [InlineData("/bff/callback?code=a&state=b")]
    public async Task Sign_in_requests_from_one_address_are_limited(string path)
    {
        var browser = NewBrowser();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < BffEndpoints.SignInPermits + 1; i++)
        {
            statuses.Add((await browser.SendAsync(HttpMethod.Get, path)).Response.StatusCode);
        }

        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses.Take(BffEndpoints.SignInPermits));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await browser.SendAsync(HttpMethod.Get, "/bff/user")).Response.StatusCode);
    }

    [Theory]
    [Trait("FR", "FR-CON-001")]
    [InlineData("/bff/api")]
    [InlineData("/bff/api/")]
    [InlineData("/bff/api//organizations")]
    [InlineData("/bff/api/organizations/..%2F..%2Fsetup")]
    [InlineData("/bff/api/organizations%5C..%5Csetup")]
    public async Task The_proxy_reaches_nothing_but_the_admin_api(string path)
    {
        var (browser, _) = await SignInAsync();

        var (response, body) = await browser.SendAsync(HttpMethod.Get, path);

        Assert.True(response.StatusCode == HttpStatusCode.NotFound || body.Contains("\"path\":\"/admin/v1/", StringComparison.Ordinal), $"{(int)response.StatusCode} {body}");
        Assert.DoesNotContain("\"path\":\"/setup", body, StringComparison.Ordinal);
    }

    private async Task<(Browser Browser, string Csrf)> SignInAtTenantAsync()
    {
        _tokens.Issuer = TenantOrigin + "/";
        return await SignInAsync(NewBrowser(TenantOrigin));
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    [Trait("AS", "AS-CON-09")]
    public async Task A_tenant_signs_in_on_its_own_host_with_its_own_client_secret_and_administers_only_itself()
    {
        var browser = NewBrowser(TenantOrigin);
        var (login, _) = await browser.SendAsync(HttpMethod.Get, "/bff/login", ("X-Forwarded-Host", "evil.example"));
        var location = login.Headers.Location!;
        var sent = QueryHelpers.ParseQuery(location.Query);
        Assert.StartsWith(TenantOrigin + "/connect/authorize?", location.ToString(), StringComparison.Ordinal);
        Assert.Equal(TenantOrigin + "/bff/callback", sent["redirect_uri"]);

        _tokens.Nonce = sent["nonce"];
        _tokens.Issuer = TenantOrigin + "/";
        var (callback, body) = await browser.SendAsync(HttpMethod.Get, "/bff/callback?code=c1&state=" + sent["state"]);

        Assert.True(callback.StatusCode == HttpStatusCode.Redirect, body);
        Assert.Equal(TenantOrigin + "/bff/callback", _tokens.LastForm["redirect_uri"]);
        Assert.Equal("tenant.example.test", _tokens.LastHost);
        Assert.Equal(new BffTenant(Tenant, false, new Uri(TenantOrigin)), Assert.Single(_secrets.Asked));
        var (_, user) = await browser.SendAsync(HttpMethod.Get, "/bff/user");
        var session = JsonDocument.Parse(user).RootElement;
        Assert.Equal(Tenant.ToString(), session.GetProperty("organization").GetString());
        var (write, echoed) = await browser.SendAsync(HttpMethod.Post, "/bff/api/organizations/x/settings", ("Origin", TenantOrigin), ("X-CSRF-Token", session.GetProperty("csrfToken").GetString()!));
        Assert.True(write.StatusCode == HttpStatusCode.OK, echoed);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, "/console/")).Response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    [Trait("AS", "AS-CON-09")]
    public async Task A_session_works_only_on_the_host_that_created_it_and_one_hosts_origin_may_not_write_on_another()
    {
        var (platform, platformCsrf) = await SignInAsync();
        var (tenant, tenantCsrf) = await SignInAtTenantAsync();

        foreach (var (from, to) in new[] { (platform, TenantOrigin), (tenant, Origin) })
        {
            var elsewhere = NewBrowser(to);
            foreach (var (name, value) in from.Cookies)
            {
                elsewhere.Cookies[name] = value;
            }

            Assert.Equal(HttpStatusCode.Unauthorized, (await elsewhere.SendAsync(HttpMethod.Get, "/bff/api/organizations")).Response.StatusCode);
            Assert.Contains("\"authenticated\":false", (await elsewhere.SendAsync(HttpMethod.Get, "/bff/user")).Body, StringComparison.Ordinal);
        }

        var (crossed, body) = await tenant.SendAsync(HttpMethod.Post, "/bff/api/x", ("Origin", Origin), ("X-CSRF-Token", tenantCsrf));
        Assert.Equal(HttpStatusCode.Forbidden, crossed.StatusCode);
        Assert.Equal("csrf.invalid", Code(body));
        Assert.Equal(HttpStatusCode.Forbidden, (await platform.SendAsync(HttpMethod.Post, "/bff/api/x", ("Origin", TenantOrigin), ("X-CSRF-Token", platformCsrf))).Response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    [Trait("AS", "AS-CON-09")]
    public async Task Another_name_of_a_tenant_that_is_not_its_registered_hostname_serves_no_console()
    {
        var alias = NewBrowser("https://alias.example.test");

        foreach (var path in new[] { "/bff/login", "/bff/callback?code=a&state=b", "/bff/user", "/bff/logout", "/bff/api/organizations", "/console/" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await alias.SendAsync(HttpMethod.Get, path)).Response.StatusCode);
        }
    }

    [Theory]
    [Trait("FR", "FR-CON-001")]
    [Trait("AS", "AS-CON-09")]
    [InlineData("https://platform.example.test", true, "https://platform.example.test")]
    [InlineData("https://platform.example.test", false, "https://acme.example.test")]
    [InlineData("https://platform.example.test:18443", false, "https://acme.example.test:18443")]
    [InlineData("http://localhost:8080", true, "http://localhost:8080")]
    [InlineData("http://localhost:8080", false, null)]
    public void A_hosts_origin_comes_from_the_configured_address_and_the_organizations_registered_hostname(string configured, bool isPlatform, string? expected)
    {
        var options = BffOptions.Create(configured, null, Convert.ToBase64String(new byte[32]), ClientId);

        var origin = options.OriginFor(isPlatform, new Uri("https://acme.example.test/"));

        Assert.Equal(expected, origin?.GetLeftPart(UriPartial.Authority));
    }

    [Theory]
    [Trait("FR", "FR-CON-001")]
    [InlineData("https://evil.example/", "/console/")]
    [InlineData("//evil.example/", "/console/")]
    [InlineData("/console/../auth/login", "/console/")]
    [InlineData("/console/\\evil.example", "/console/")]
    [InlineData("/console/%2e%2e/", "/console/")]
    [InlineData("/consoleevil", "/console/")]
    [InlineData("/console/users", "/console/users")]
    public async Task Sign_in_returns_only_to_a_page_of_the_console(string asked, string expected)
    {
        var browser = NewBrowser();
        var sent = await StartSignInAsync(browser, "?returnTo=" + Uri.EscapeDataString(asked));

        var (response, _) = await browser.SendAsync(HttpMethod.Get, "/bff/callback?code=c1&state=" + sent["state"]);

        Assert.Equal(expected, response.Headers.Location!.OriginalString);
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    public async Task Step_up_asks_the_authorization_server_for_a_new_authentication()
    {
        var sent = await StartSignInAsync(NewBrowser(), "?reauthenticate=true");

        Assert.Equal("login", sent["prompt"]);
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    public async Task Only_the_console_itself_can_sign_out_and_signing_out_ends_both_sessions()
    {
        var (browser, _) = await SignInAsync();

        var (refused, _) = await browser.SendAsync(HttpMethod.Get, "/bff/logout", ("Sec-Fetch-Site", "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Single(_store.Rows);

        var (response, _) = await browser.SendAsync(HttpMethod.Get, "/bff/logout", ("Sec-Fetch-Site", "same-origin"));
        Assert.StartsWith(Origin + "/connect/logout?client_id=" + ClientId + "&id_token_hint=", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Empty(_store.Rows);
        Assert.DoesNotContain("__Host-synvro_console", browser.Cookies.Keys);
    }

    [Fact]
    [Trait("FR", "FR-CON-001")]
    public async Task The_console_files_are_served_with_a_strict_policy_and_nothing_outside_them()
    {
        var browser = NewBrowser();
        var nonces = new HashSet<string>();
        foreach (var path in new[] { "/console/", "/console/users", "/console/index.html" })
        {
            var (page, html) = await browser.SendAsync(HttpMethod.Get, path);
            Assert.Contains("<title>console</title>", html, StringComparison.Ordinal);
            var policy = page.Headers.GetValues("Content-Security-Policy").Single();
            Assert.DoesNotContain("unsafe", policy, StringComparison.Ordinal);
            // A fresh nonce for each page, in the policy and in the page: only style elements the Console makes with it are allowed.
            var nonce = System.Text.RegularExpressions.Regex.Match(html, "content=\"([A-Za-z0-9_-]{22,})\"").Groups[1].Value;
            Assert.Equal(ConsoleAssets.Policy(nonce), policy);
            Assert.Contains($"style-src 'self' 'nonce-{nonce}';", policy, StringComparison.Ordinal);
            Assert.Contains("script-src 'self';", policy, StringComparison.Ordinal);
            Assert.True(nonces.Add(nonce), "a nonce must not repeat");
            Assert.Equal("no-store", page.Headers.CacheControl!.ToString());
        }

        var (script, _) = await browser.SendAsync(HttpMethod.Get, "/console/assets/app-abc.js");
        Assert.Contains("immutable", script.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        foreach (var path in new[] { "/console/assets/missing.js", "/console/..%2F..%2Fetc%2Fpasswd.txt" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync(HttpMethod.Get, path)).Response.StatusCode);
        }
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [InlineData(null, null, "k", "Console:PublicOrigin")]
    [InlineData("http://auth.example.com", null, "k", "Console:PublicOrigin")]
    [InlineData("https://auth.example.com/path", null, "k", "Console:PublicOrigin")]
    [InlineData("https://auth.example.com", "http://auth.example.com", "k", "Console:BackchannelAddress")]
    [InlineData("https://auth.example.com", null, null, "Console:SessionKey")]
    [InlineData("https://auth.example.com", null, "c2hvcnQ=", "Console:SessionKey")]
    public void Unsafe_or_missing_settings_stop_the_host(string? origin, string? backchannel, string? key, string setting)
    {
        key = key == "k" ? Convert.ToBase64String(new byte[32]) : key;

        var error = Assert.Throws<InvalidOperationException>(() => BffOptions.Create(origin, backchannel, key, ClientId));

        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
    }
}

internal static class BffTestText
{
    public static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
