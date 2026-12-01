using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Tests;

/// <summary>The login page and logout (FR-AUT-001, FR-AUT-005, AS-AUT-01, AS-AUT-06, AS-AUT-11): server-rendered, strict CSP, CSRF token, uniform failures, safe session cookie.</summary>
public sealed partial class LoginPageTests : IAsyncLifetime
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();
    private const string ReturnUrl = "/connect/authorize?client_id=spa-app&redirect_uri=https%3A%2F%2Fspa.example.com%2Fcb&response_type=code&state=xyz";

    // FR-RLM-009: the owner recovery page is the second place the login may return to, and only with a token of the shape this product issues.
    [Theory]
    [Trait("FR", "FR-RLM-009")]
    [Trait("AS", "AS-RLM-29")]
    [InlineData("/auth/accept-owner-recovery?token=Ab0-_xyz", true)]
    [InlineData("/auth/accept-owner-recovery", false)]
    [InlineData("/auth/accept-owner-recovery?token=", false)]
    [InlineData("/auth/accept-owner-recovery?token=abc&next=https://evil.example", false)]
    [InlineData("/auth/accept-owner-recovery?token=abc#x", false)]
    [InlineData("/auth/accept-owner-recovery?token=a%26b", false)]
    [InlineData("/auth/accept-owner-recovery?token=a\r\nb", false)]
    [InlineData("/auth/accept-owner-recoveryX?token=abc", false)]
    [InlineData("//evil.example/auth/accept-owner-recovery?token=abc", false)]
    [InlineData("https://evil.example/auth/accept-owner-recovery?token=abc", false)]
    public void The_login_returns_to_the_owner_recovery_page_only_with_a_token_and_nothing_else(string url, bool safe) =>
        Assert.Equal(safe, AuthFlowsEndpoints.IsSafeReturnUrl(url));

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor(IHttpContextAccessor http) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => http.HttpContext?.Request.Host.Host == "a.auth.localhost"
            ? new Ctx(new OrganizationId(Org), "a", new Uri("https://a.auth.localhost/"))
            : null;
    }

    private sealed class Authenticator : IPasswordAuthenticator
    {
        public List<string?> Identifiers { get; } = [];

        public Task<Result<AuthenticatedUser>> AuthenticateAsync(Guid organizationId, string? identifier, string? password, string? browser, CancellationToken ct)
        {
            Identifiers.Add(identifier);
            return Task.FromResult(organizationId == Org && identifier == "ada@example.com" && password == "correct-horse-battery"
                ? Result.Success(new AuthenticatedUser(User, "ada@example.com", "Ada"))
                : Result.Failure<AuthenticatedUser>(Error.Unauthorized("authn.invalid_credentials", "The username or password is incorrect.")));
        }
    }

    /// <summary>Stands in for module 004: no password here has to be replaced.</summary>
    private sealed class NothingForced : IForcedPasswordChange
    {
        public Task<string?> BeginAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<bool> IsOpenAsync(Guid organizationId, string? challenge, CancellationToken ct) => Task.FromResult(false);

        public Task<Result<ForcedPasswordChanged>> CompleteAsync(Guid organizationId, string? challenge, string? newPassword, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Sessions : ISessionService
    {
        public List<(string Token, IReadOnlyList<string> Amr)> Created { get; } = [];
        public List<string?> Revoked { get; } = [];

        public Task<CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken ct)
        {
            var token = "session-token-" + Created.Count + "-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            Created.Add((token, amr));
            return Task.FromResult(new CreatedSession(token, new SessionInfo(Guid.CreateVersion7(), userId, DateTimeOffset.UtcNow, amr)));
        }

        public Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken ct) => Task.FromResult<SessionInfo?>(null);

        public Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken ct) { Revoked.Add(token); return Task.FromResult(true); }

        public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken ct) => Task.FromResult(false);

        public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken ct) => Task.FromResult(0);
    }

    private readonly Authenticator _authenticator = new();
    private readonly Sessions _sessions = new();
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddHttpContextAccessor();
                    s.AddScoped<IOrganizationContextAccessor, Accessor>();
                    s.AddSingleton<IPasswordAuthenticator>(_authenticator);
                    s.AddSingleton<ISessionService>(_sessions);
                    s.AddSingleton<IForcedPasswordChange>(new NothingForced());
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapAuthFlowsEndpoints());
                }))
            .StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient Client(string host = "a.auth.localhost") => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{host}") };

    private sealed record Page(HttpResponseMessage Response, string Html, string Csrf, string CsrfCookie);

    private static async Task<Page> LoadAsync(HttpClient client, string returnUrl = ReturnUrl)
    {
        var response = await client.GetAsync("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl));
        var html = await response.Content.ReadAsStringAsync();
        var csrf = CsrfField().Match(html).Groups[1].Value;
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.FirstOrDefault(c => c.StartsWith("__Host-synvro_csrf=", StringComparison.Ordinal)) ?? string.Empty : string.Empty;
        return new Page(response, html, csrf, cookie.Split(';')[0]);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Page page, string user, string password, string? returnUrl = ReturnUrl, string? csrfOverride = null, string? sessionCookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = user,
                ["password"] = password,
                ["return_url"] = returnUrl ?? string.Empty,
                ["csrf"] = csrfOverride ?? page.Csrf,
            }),
        };
        var cookies = string.Join("; ", new[] { page.CsrfCookie, sessionCookie }.Where(c => !string.IsNullOrEmpty(c)));
        if (cookies.Length > 0)
        {
            request.Headers.Add("Cookie", cookies);
        }

        return client.SendAsync(request);
    }

    [GeneratedRegex("name=\"csrf\" value=\"([^\"]+)\"")]
    private static partial Regex CsrfField();

    [GeneratedRegex("nonce=\"([^\"]+)\"")]
    private static partial Regex NonceAttribute();

    // ----- AS-AUT-06: strict CSP, no inline script, no tenant JavaScript, no caching -----
    [Fact]
    [Trait("FR", "FR-AUT-005")]
    [Trait("AS", "AS-AUT-06")]
    public async Task The_login_page_has_a_strict_csp_with_a_matching_nonce_and_no_script()
    {
        var page = await LoadAsync(Client());

        Assert.Equal(HttpStatusCode.OK, page.Response.StatusCode);
        var csp = page.Response.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = NonceAttribute().Match(page.Html).Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(nonce));
        Assert.Contains($"'nonce-{nonce}'", csp, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("base-uri 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", page.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" onclick=", page.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-store", page.Response.Headers.CacheControl?.ToString());
        Assert.Equal("nosniff", page.Response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", page.Response.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    [Trait("FR", "FR-AUT-005")]
    public async Task Every_page_gets_a_fresh_nonce_and_csrf_token()
    {
        var client = Client();
        var a = await LoadAsync(client);
        var b = await LoadAsync(client);

        Assert.NotEqual(NonceAttribute().Match(a.Html).Groups[1].Value, NonceAttribute().Match(b.Html).Groups[1].Value);
        Assert.NotEqual(a.Csrf, b.Csrf);
    }

    [Fact]
    [Trait("FR", "FR-AUT-005")]
    public async Task The_csrf_cookie_is_host_prefixed_secure_and_http_only()
    {
        var page = await LoadAsync(Client());
        var setCookie = page.Response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-synvro_csrf=", StringComparison.Ordinal));

        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("FR", "FR-AUT-005")]
    public async Task The_page_is_the_login_form_with_labelled_fields_and_autocomplete()
    {
        var html = (await LoadAsync(Client())).Html;

        Assert.Contains("<html lang=\"en\">", html, StringComparison.Ordinal);
        Assert.Matches("<label for=\"username\">", html);
        Assert.Matches("<label for=\"password\">", html);
        Assert.Contains("autocomplete=\"username\"", html, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"current-password\"", html, StringComparison.Ordinal);
        Assert.Contains("method=\"post\"", html, StringComparison.Ordinal);
    }

    // ----- return_url: only the authorize endpoint of this host (no open redirect) -----
    [Theory]
    [Trait("FR", "FR-AUT-005")]
    [InlineData("https://evil.example.com/")]
    [InlineData("//evil.example.com/connect/authorize")]
    [InlineData("/\\evil.example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/admin")]
    [InlineData("")]
    public async Task A_return_url_outside_the_authorize_endpoint_is_refused(string returnUrl)
    {
        var response = await Client().GetAsync("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-AUT-005")]
    public async Task The_return_url_is_html_encoded_in_the_page()
    {
        var page = await LoadAsync(Client(), "/connect/authorize?state=\"><script>alert(1)</script>");

        Assert.DoesNotContain("<script", page.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&quot;&gt;&lt;script&gt;", page.Html, StringComparison.Ordinal);
    }

    // ----- login -----
    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("AS", "AS-AUT-11")]
    public async Task A_successful_login_sets_a_safe_session_cookie_and_returns_to_authorize()
    {
        var client = Client();
        var page = await LoadAsync(client);

        var response = await PostAsync(client, page, "ada@example.com", "correct-horse-battery");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(ReturnUrl, response.Headers.Location!.OriginalString);
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-synvro_session=", StringComparison.Ordinal));
        Assert.Contains(_sessions.Created.Single().Token, cookie, StringComparison.Ordinal);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", cookie, StringComparison.OrdinalIgnoreCase); // a browser-session cookie; the server enforces lifetimes
        Assert.Equal(["pwd"], _sessions.Created.Single().Amr);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-synvro_csrf=;", StringComparison.Ordinal) || c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));
    }

    // AS-AUT-11: no session fixation: an existing session is revoked when a new one is created.
    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("AS", "AS-AUT-11")]
    public async Task Logging_in_replaces_an_existing_session()
    {
        var client = Client();
        var page = await LoadAsync(client);

        var response = await PostAsync(client, page, "ada@example.com", "correct-horse-battery", sessionCookie: "__Host-synvro_session=old-fixated-token");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(["old-fixated-token"], _sessions.Revoked);
    }

    // AS-AUT-01: the response for an unknown user and for a wrong password is identical.
    [Fact]
    [Trait("FR", "FR-AUT-001")]
    [Trait("AS", "AS-AUT-01")]
    public async Task Unknown_user_and_wrong_password_get_the_same_response_and_no_session()
    {
        var client = Client();
        var page1 = await LoadAsync(client);
        var unknown = await PostAsync(client, page1, "nobody@example.com", "whatever-password");
        var page2 = await LoadAsync(client);
        var wrong = await PostAsync(client, page2, "ada@example.com", "wrong-password-123");

        Assert.Equal(unknown.StatusCode, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        string Normalize(string html) => NonceAttribute().Replace(CsrfField().Replace(html, "name=\"csrf\" value=\"X\""), "nonce=\"N\"").Replace("nobody@example.com", "U").Replace("ada@example.com", "U");
        Assert.Equal(Normalize(await unknown.Content.ReadAsStringAsync()), Normalize(await wrong.Content.ReadAsStringAsync()));
        Assert.Contains("The username or password is incorrect", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(_sessions.Created);
        Assert.False(wrong.Headers.Contains("Set-Cookie") && wrong.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith("__Host-synvro_session=", StringComparison.Ordinal)));
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task The_password_is_never_echoed_back_but_the_username_is_kept()
    {
        var client = Client();
        var page = await LoadAsync(client);

        var html = await (await PostAsync(client, page, "ada@example.com", "wrong-password-123")).Content.ReadAsStringAsync();

        Assert.DoesNotContain("wrong-password-123", html, StringComparison.Ordinal);
        Assert.Contains("value=\"ada@example.com\"", html, StringComparison.Ordinal);
    }

    // ----- CSRF -----
    [Theory]
    [Trait("FR", "FR-AUT-005")]
    [InlineData("missing")]
    [InlineData("wrong")]
    public async Task A_post_without_a_matching_csrf_token_is_refused_and_never_authenticates(string mode)
    {
        var client = Client();
        var page = await LoadAsync(client);

        var response = mode == "missing"
            ? await PostAsync(client, page with { CsrfCookie = string.Empty }, "ada@example.com", "correct-horse-battery")
            : await PostAsync(client, page, "ada@example.com", "correct-horse-battery", csrfOverride: "not-the-token");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_authenticator.Identifiers);
        Assert.Empty(_sessions.Created);
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task A_post_with_an_unsafe_return_url_is_refused_before_authenticating()
    {
        var client = Client();
        var page = await LoadAsync(client);

        var response = await PostAsync(client, page, "ada@example.com", "correct-horse-battery", returnUrl: "https://evil.example.com/");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_sessions.Created);
    }

    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task Oversized_input_is_refused()
    {
        var client = Client();
        var page = await LoadAsync(client);

        var response = await PostAsync(client, page, new string('a', 5000), new string('b', 5000));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_authenticator.Identifiers);
    }

    // ----- organization -----
    [Fact]
    [Trait("FR", "FR-AUT-001")]
    public async Task A_host_without_an_organization_gets_421()
    {
        var response = await Client("unknown.auth.localhost").GetAsync("/auth/login?return_url=" + Uri.EscapeDataString(ReturnUrl));
        Assert.Equal((HttpStatusCode)421, response.StatusCode);
    }

    // ----- logout -----
    [Fact]
    [Trait("FR", "FR-AUT-004")]
    public async Task Logout_revokes_the_session_and_clears_the_cookie()
    {
        var client = Client();
        var page = await LoadAsync(client);
        var request = new HttpRequestMessage(HttpMethod.Post, "/auth/logout")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = page.Csrf }),
        };
        request.Headers.Add("Cookie", page.CsrfCookie + "; __Host-synvro_session=live-token");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(["live-token"], _sessions.Revoked);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-synvro_session=;", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    public async Task Logout_needs_the_csrf_token()
    {
        var response = await Client().PostAsync("/auth/logout", new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_sessions.Revoked);
    }
}
