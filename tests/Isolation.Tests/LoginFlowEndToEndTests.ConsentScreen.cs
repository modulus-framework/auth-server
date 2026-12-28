using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Applications.Application;

namespace Synvro.Isolation.Tests;

/// <summary>The consent screen of the authorization flow (FR-CNS-001, FR-CNS-002; AS-CNS-01 to AS-CNS-04).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private static readonly string[] Asked = ["openid", "profile", "orders.read"];

    private async Task<(string ClientId, Guid Id)> CreateConsentAppAsync(bool firstParty = false, string? consentMode = null)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "x", new Uri("https://a.auth.localhost/")));
        await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateScopeCommand("orders.read", null, null)); // refused when an earlier test registered it
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateApplicationCommand("Orders <App>", "spa", [Redirect], [.. Asked, "email", "offline_access"], null, false, null, FirstParty: firstParty, ConsentMode: consentMode));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return (created.Value.Application.ClientId, created.Value.Application.Id);
    }

    private static string Url(string clientId, string challenge, IEnumerable<string> scopes, string? prompt = null) =>
        $"/connect/authorize?client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(Redirect)}&response_type=code&scope={Uri.EscapeDataString(string.Join(' ', scopes))}&state=s1&nonce=n1&code_challenge={challenge}&code_challenge_method=S256"
        + (prompt is null ? string.Empty : "&prompt=" + prompt);

    /// <summary>A signed-in browser of a new user, signed in through a first-party application.</summary>
    private async Task<(Browser Browser, Guid UserId)> NewConsentUserAsync()
    {
        var username = "cns-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var (_, browser) = await SignInAsync(await CreateSpaAsync(OrgA), username, Pkce().Challenge);
        return (browser, userId);
    }

    private static async Task<(string Html, string ReturnUrl, string[] Offered)> ScreenAsync(Browser browser, HttpResponseMessage authorize)
    {
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var location = authorize.Headers.Location!.OriginalString;
        Assert.StartsWith("/auth/consent?return_url=", location, StringComparison.Ordinal);
        var page = await browser.GetAsync(location);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        return (html, WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value), [.. Regex.Matches(html, "name=\"scopes\" value=\"([^\"]+)\"").Select(m => m.Groups[1].Value)]);
    }

    private static async Task<HttpResponseMessage> DecideAsync(Browser browser, string html, string returnUrl, string decision, params string[] scopes)
    {
        var form = new List<KeyValuePair<string, string>> { new("csrf", CsrfField().Match(html).Groups[1].Value), new("return_url", returnUrl), new("decision", decision) };
        form.AddRange(scopes.Select(s => new KeyValuePair<string, string>("scopes", s)));
        return await browser.SendAsync(HttpMethod.Post, "/auth/consent", form);
    }

    private static async Task<JsonElement> ExchangeAsync(Browser browser, HttpResponseMessage authorize, string clientId, string verifier)
    {
        Assert.StartsWith(Redirect, authorize.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var token = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = Param(authorize.Headers.Location!, "code"), ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect });
        var body = await token.Content.ReadAsStringAsync();
        Assert.True(token.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private Task<string> GrantedAsync(Guid user, Guid application) =>
        ScalarAsync("SELECT coalesce((SELECT array_to_string(granted_scopes, ' ') FROM consent.user_consents WHERE organization_id = @o AND user_id = @u AND application_id = @a AND revoked_at IS NULL), '')", ("o", OrgA), ("u", user), ("a", application));

    [Fact]
    [Trait("FR", "FR-CNS-001")]
    [Trait("AS", "AS-CNS-01")]
    public async Task Only_the_approved_scopes_are_stored_and_reach_the_token()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var (clientId, app) = await CreateConsentAppAsync();
        var (verifier, challenge) = Pkce();

        var (html, returnUrl, offered) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, challenge, Asked)));
        Assert.Equal(Asked.Order(), offered.Order());
        Assert.Contains("Orders &lt;App&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Orders <App>", html, StringComparison.Ordinal);

        var decided = await DecideAsync(browser, html, returnUrl, "allow", "profile", "email"); // email was never asked for
        var tokens = await ExchangeAsync(browser, await browser.GetAsync(decided.Headers.Location!.OriginalString), clientId, verifier);

        Assert.Equal("profile", await GrantedAsync(userId, app));
        Assert.Equal("profile", new JsonWebToken(tokens.GetProperty("access_token").GetString()!).Claims.Single(c => c.Type == "scope").Value);
        Assert.False(tokens.TryGetProperty("id_token", out _));
    }

    [Fact]
    [Trait("FR", "FR-CNS-001")]
    public async Task Denying_answers_access_denied_and_records_nothing()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var (clientId, app) = await CreateConsentAppAsync();
        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, Asked)));

        var back = await browser.GetAsync((await DecideAsync(browser, html, returnUrl, "deny", Asked)).Headers.Location!.OriginalString);

        Assert.StartsWith(Redirect, back.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal("access_denied", Param(back.Headers.Location!, "error"));
        Assert.Equal(string.Empty, await GrantedAsync(userId, app));
    }

    [Fact]
    [Trait("FR", "FR-CNS-001")]
    public async Task A_decision_without_the_antiforgery_value_or_a_session_changes_nothing()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var (clientId, app) = await CreateConsentAppAsync();
        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, Asked)));

        var forged = await browser.PostAsync("/auth/consent", new Dictionary<string, string> { ["csrf"] = "wrong", ["return_url"] = returnUrl, ["decision"] = "allow", ["scopes"] = "profile" });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var stranger = new Browser(_host);
        stranger.SetCookie("__Host-synvro_csrf", browser.Cookie("__Host-synvro_csrf")!);
        var anonymous = await DecideAsync(stranger, html, returnUrl, "allow", "profile");
        Assert.StartsWith("/auth/login", anonymous.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(string.Empty, await GrantedAsync(userId, app));
    }

    [Theory]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-CNS-04")]
    [InlineData("UPDATE consent.user_consents SET expires_at = now() WHERE organization_id = @o AND user_id = @u")]
    [InlineData("UPDATE consent.user_consents SET revoked_at = now() WHERE organization_id = @o AND user_id = @u")]
    public async Task A_refresh_token_stops_working_with_the_consent_it_was_issued_under(string end)
    {
        var (browser, userId) = await NewConsentUserAsync();
        var (clientId, _) = await CreateConsentAppAsync();
        var (verifier, challenge) = Pkce();
        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, challenge, ["openid", "offline_access"])));
        var decided = await DecideAsync(browser, html, returnUrl, "allow", "openid", "offline_access");
        var tokens = await ExchangeAsync(browser, await browser.GetAsync(decided.Headers.Location!.OriginalString), clientId, verifier);
        Task<HttpResponseMessage> RefreshAsync(string token) =>
            browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = token, ["client_id"] = clientId });
        var first = await RefreshAsync(tokens.GetProperty("refresh_token").GetString()!);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var next = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement.GetProperty("refresh_token").GetString()!;

        // Ended in the store only: nothing revoked the tokens, as after an expiry.
        await ScalarAsync($"WITH u AS ({end} RETURNING 1) SELECT count(*)::text FROM u", ("o", OrgA), ("u", userId));
        var second = await RefreshAsync(next);

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Contains("invalid_grant", await second.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-CNS-02")]
    public async Task A_first_party_application_shows_no_screen_and_the_consent_is_recorded()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var (clientId, app) = await CreateConsentAppAsync(firstParty: true);

        var authorize = await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", "profile"]));

        Assert.StartsWith(Redirect, authorize.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal("openid profile", await GrantedAsync(userId, app));
        Assert.Equal("t", await ScalarAsync("SELECT CASE WHEN expires_at - granted_at = interval '365 days' THEN 't' ELSE 'f' END FROM consent.user_consents WHERE organization_id = @o AND user_id = @u AND application_id = @a", ("o", OrgA), ("u", userId), ("a", app)));
    }

    [Fact]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-CNS-02")]
    public async Task Explicit_every_time_asks_on_each_authorization_and_an_approval_serves_one_only()
    {
        var (browser, _) = await NewConsentUserAsync();
        var (clientId, _) = await CreateConsentAppAsync(consentMode: "explicit-every-time");
        var url = Url(clientId, Pkce().Challenge, Asked);
        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(url));
        var decided = await DecideAsync(browser, html, returnUrl, "allow", Asked);
        var decision = browser.Cookie("__Host-synvro_consent")!;
        var first = await browser.GetAsync(decided.Headers.Location!.OriginalString);
        Assert.StartsWith(Redirect, first.Headers.Location!.OriginalString, StringComparison.Ordinal);

        browser.SetCookie("__Host-synvro_consent", decision); // replayed
        var (_, _, offered) = await ScreenAsync(browser, await browser.GetAsync(url));

        Assert.Equal(Asked.Order(), offered.Order());
    }

    [Fact]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-CNS-03")]
    public async Task Only_new_scopes_are_asked_and_an_expired_consent_is_asked_again()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var (clientId, app) = await CreateConsentAppAsync();
        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", "profile"])));
        await DecideAsync(browser, html, returnUrl, "allow", "openid", "profile");

        var silent = await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", "profile"], "none"));
        Assert.NotEmpty(Param(silent.Headers.Location!, "code"));
        var refused = await browser.GetAsync(Url(clientId, Pkce().Challenge, Asked, "none"));
        Assert.Equal("consent_required", Param(refused.Headers.Location!, "error"));
        var (html2, returnUrl2, offered) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, Asked)));
        Assert.Equal(["orders.read"], offered);
        await DecideAsync(browser, html2, returnUrl2, "allow", "orders.read");
        Assert.Equal("openid orders.read profile", await GrantedAsync(userId, app));

        await ScalarAsync("UPDATE consent.user_consents SET expires_at = now() - interval '1 second' WHERE organization_id = @o AND user_id = @u AND application_id = @a RETURNING '1'", ("o", OrgA), ("u", userId), ("a", app));
        var (_, _, again) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, Asked)));
        Assert.Equal(Asked.Order(), again.Order());
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("FR", "FR-CNS-001")]
    [Trait("AS", "AS-APP-33")]
    public async Task The_screen_shows_the_organizations_texts_for_a_registered_scope()
    {
        var (browser, _) = await NewConsentUserAsync();
        var name = "reports." + Guid.NewGuid().ToString("N");
        var bare = "bare." + Guid.NewGuid().ToString("N");
        string clientId;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "x", new Uri("https://a.auth.localhost/")));
            var bus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
            Assert.True((await bus.SendAsync(new CreateScopeCommand(name, "Read <reports>", "Monthly & yearly reports"))).IsSuccess);
            Assert.True((await bus.SendAsync(new CreateScopeCommand(bare, null, null))).IsSuccess);
            var created = await bus.SendAsync(new CreateApplicationCommand("Reports", "spa", [Redirect], ["openid", name, bare], null, false, null));
            clientId = created.Value.Application.ClientId;
        }

        var (html, _, offered) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", name, bare])));
        Assert.Equal(3, offered.Length);
        Assert.Contains("Read &lt;reports&gt;<br><small>Monthly &amp; yearly reports</small>", html, StringComparison.Ordinal);
        Assert.Contains($"> {bare}</label>", html, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-CNS-002")]
    public async Task Narrowing_a_consent_ends_the_applications_earlier_tokens()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var (clientId, app) = await CreateConsentAppAsync();
        var (verifier, challenge) = Pkce();
        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, challenge, ["openid", "profile", "offline_access"])));
        var decided = await DecideAsync(browser, html, returnUrl, "allow", "openid", "profile", "offline_access");
        var refresh = (await ExchangeAsync(browser, await browser.GetAsync(decided.Headers.Location!.OriginalString), clientId, verifier)).GetProperty("refresh_token").GetString()!;

        var (html2, returnUrl2, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, challenge, ["openid", "profile"], "consent")));
        await DecideAsync(browser, html2, returnUrl2, "allow", "openid");

        Assert.Equal("offline_access openid", await GrantedAsync(userId, app));
        var again = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }
}
