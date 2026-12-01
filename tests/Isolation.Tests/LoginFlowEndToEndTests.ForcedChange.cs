using System.Net;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Isolation.Tests;

/// <summary>A password that must be replaced before a sign-in completes (FR-USR-003, "forced change"; owner decisions 2026-12-01), on the real stack.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private const string ForcedPath = "/auth/login/password";
    private const string ForcedCookie = "__Host-synvro_password";
    private const string ForcedTitle = "Choose a new password";

    private Task MarkAsync(Guid user) => ExecAsync("UPDATE users.password_credentials SET must_change = true WHERE user_id = @u", ("u", user));

    private Task<string> MarkedAsync(Guid user) => OfUserAsync("SELECT must_change::text FROM users.password_credentials WHERE organization_id = @o AND user_id = @u", user);

    private Task<string> AllSessionsAsync(Guid user) => OfUserAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", user);

    /// <summary>A user with a marked password who has just typed it.</summary>
    private async Task<(Browser Browser, Guid UserId, string ClientId, string Challenge, string Html, string ReturnUrl)> AtTheForcedStepAsync()
    {
        var username = "forced-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        await MarkAsync(userId);
        var clientId = await CreateSpaAsync(OrgA);
        var challenge = Pkce().Challenge;
        var (browser, response, html, returnUrl) = await PasswordStepAsync(clientId, username, challenge);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (browser, userId, clientId, challenge, html, returnUrl);
    }

    private static Task<HttpResponseMessage> ChooseAsync(Browser browser, string html, string returnUrl, string next, string? repeat = null) =>
        browser.PostAsync(ForcedPath, new Dictionary<string, string> { ["csrf"] = CsrfField().Match(html).Groups[1].Value, ["return_url"] = returnUrl, ["password"] = next, ["confirm"] = repeat ?? next });

    /// <summary>The change step refused: back to the sign-in, with no session.</summary>
    private static void AssertStartsOver(Browser browser, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/auth/login?return_url=", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-39")]
    public async Task An_initial_password_signs_in_only_after_a_new_one_is_chosen_and_only_once()
    {
        var username = "first-" + Guid.NewGuid().ToString("N")[..8];
        Guid userId;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")));
            var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateUserCommand(username, null, "Ada", Password, null));
            Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
            userId = created.Value.Id;
        }

        Assert.Equal("true", await MarkedAsync(userId));
        var clientId = await CreateSpaAsync(OrgA);
        var challenge = Pkce().Challenge;

        var (browser, response, html, returnUrl) = await PasswordStepAsync(clientId, username, challenge);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(ForcedTitle, html, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
        Assert.Null(browser.Cookie("__Host-synvro_browser"));
        Assert.Equal("0", await AllSessionsAsync(userId));
        Assert.StartsWith("/auth/login", (await browser.GetAsync(AuthorizeUrl(clientId, challenge))).Headers.Location!.OriginalString, StringComparison.Ordinal);

        var done = await ChooseAsync(browser, html, returnUrl, Chosen);

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal(returnUrl, done.Headers.Location!.OriginalString);
        Assert.NotNull(browser.Cookie("__Host-synvro_session"));
        Assert.Null(browser.Cookie(ForcedCookie));
        Assert.StartsWith(Redirect, (await browser.GetAsync(returnUrl)).Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal("false", await MarkedAsync(userId));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'user.password.change' AND actor_id = @u AND target_id = @t", ("o", OrgA), ("u", userId), ("t", userId.ToString())));
        Assert.Equal("true", await ScalarAsync("SELECT (payload->'data'->>'AtSignIn') FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.password_changed' AND payload->'data'->>'UserId' = @u", ("o", OrgA), ("u", userId.ToString())));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND (position(@a in payload::text) > 0 OR position(@b in payload::text) > 0)", ("o", OrgA), ("a", Password), ("b", Chosen)));
        Assert.True(await SignsInAsync(username, Chosen));
        Assert.False(await SignsInAsync(username, Password));

        // The next sign-in does not ask again.
        var again = new Browser(_host);
        var login = await (await again.GetAsync((await again.GetAsync(AuthorizeUrl(clientId, challenge))).Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var second = await again.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Chosen, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(login).Groups[1].Value });
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.NotNull(again.Cookie("__Host-synvro_session"));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-41")]
    public async Task When_an_administrator_requires_a_change_open_access_ends_and_the_next_sign_in_asks_for_it()
    {
        var username = "ordered-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (verifier, challenge) = Pkce();
        var (code, browser) = await SignInAsync(clientId, username, challenge);
        Assert.True((await browser.TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect })).IsSuccessStatusCode);
        var validTokens = "SELECT count(*) FROM protocol.oidc_tokens WHERE organization_id = @o AND subject = @u AND status = 'valid'";
        Assert.NotEqual("0", await ScalarAsync(validTokens, ("o", OrgA), ("u", userId.ToString())));

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")));
            var required = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new RequirePasswordChangeCommand(userId));
            Assert.True(required.IsSuccess, required.IsFailure ? required.Error.Code : null);
        }

        Assert.Equal("0", await LiveSessionsAsync(userId));
        Assert.Equal("0", await ScalarAsync(validTokens, ("o", OrgA), ("u", userId.ToString())));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/account/security")).StatusCode);

        var (next, response, html, _) = await PasswordStepAsync(clientId, username, Pkce().Challenge);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(ForcedTitle, html, StringComparison.Ordinal);
        Assert.Null(next.Cookie("__Host-synvro_session"));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-39")]
    [InlineData(Password, null, "used this password recently")]
    [InlineData("short-one-1", null, "The password must have at least")]
    [InlineData(Chosen, "violet-harbour-lantern-48", "do not match")]
    public async Task A_refused_new_password_keeps_the_step_open_and_creates_no_session(string next, string? repeat, string message)
    {
        var (browser, userId, _, _, html, returnUrl) = await AtTheForcedStepAsync();
        var hash = await StoredHashAsync(userId);

        var refused = await ChooseAsync(browser, html, returnUrl, next, repeat);
        var refusedHtml = await refused.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains(message, WebUtility.HtmlDecode(refusedHtml), StringComparison.Ordinal);
        Assert.Equal(hash, await StoredHashAsync(userId));
        Assert.Equal("true", await MarkedAsync(userId));
        Assert.Equal("0", await AllSessionsAsync(userId));
        Assert.Equal("0", await ChangeEventsAsync(userId));
        Assert.Equal(HttpStatusCode.Redirect, (await ChooseAsync(browser, refusedHtml, returnUrl, Chosen)).StatusCode);
        Assert.Equal("1", await LiveSessionsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-40")]
    public async Task With_an_authenticator_the_second_step_comes_first_and_the_password_alone_does_not_reach_the_change()
    {
        var username = "forced-mfa-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var secret = await EnrolTotpAsync(OrgA, userId);
        await MarkAsync(userId);
        var (browser, _, html, returnUrl) = await PasswordStepAsync(await CreateSpaAsync(OrgA), username, Pkce().Challenge);
        Assert.Contains("Verify your sign-in", html, StringComparison.Ordinal);
        Assert.Null(browser.Cookie(ForcedCookie));

        // The second step's cookie is not the change step's.
        var skipping = new Browser(_host);
        skipping.SetCookie(ForcedCookie, browser.Cookie("__Host-synvro_mfa")!);
        skipping.SetCookie("__Host-synvro_csrf", CsrfField().Match(html).Groups[1].Value);
        AssertStartsOver(skipping, await ChooseAsync(skipping, html, returnUrl, Chosen));

        var code = await SubmitCodeAsync(browser, html, returnUrl, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1));
        var codeHtml = await code.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, code.StatusCode);
        Assert.Contains(ForcedTitle, codeHtml, StringComparison.Ordinal);
        Assert.Equal("0", await AllSessionsAsync(userId));
        Assert.Equal(HttpStatusCode.Redirect, (await ChooseAsync(browser, codeHtml, returnUrl, Chosen)).StatusCode);
        Assert.Equal("pwd,otp,mfa", await OfUserAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-40")]
    public async Task After_a_forced_enrolment_the_change_still_comes_before_any_session()
    {
        var username = "forced-enrol-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        _platformAdmins.Active.Add((OrgA, userId));
        await MarkAsync(userId);
        var (browser, _, html, returnUrl) = await PasswordStepAsync(await CreateSpaAsync(OrgA), username, Pkce().Challenge);
        var secret = Base32Decode(WebUtility.HtmlDecode(CodeElement().Match(html).Groups[1].Value));

        var enrolled = await browser.PostAsync("/auth/login/enroll", new Dictionary<string, string> { ["csrf"] = CsrfField().Match(html).Groups[1].Value, ["return_url"] = returnUrl, ["code"] = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) });
        var codes = await enrolled.Content.ReadAsStringAsync();

        Assert.Contains("Recovery codes", codes, StringComparison.Ordinal);
        Assert.Contains("href=\"" + ForcedPath + "?return_url=", codes, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
        Assert.Equal("0", await AllSessionsAsync(userId));

        var page = await (await browser.GetAsync(ForcedPath + "?return_url=" + Uri.EscapeDataString(returnUrl))).Content.ReadAsStringAsync();
        Assert.Contains(ForcedTitle, page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await ChooseAsync(browser, page, returnUrl, Chosen)).StatusCode);
        Assert.Equal("pwd,otp,mfa", await OfUserAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-40")]
    public async Task The_change_step_works_once()
    {
        var (browser, userId, _, _, html, returnUrl) = await AtTheForcedStepAsync();
        var kept = browser.Cookie(ForcedCookie)!;
        Assert.Equal(HttpStatusCode.Redirect, (await ChooseAsync(browser, html, returnUrl, Chosen)).StatusCode);
        Assert.Equal("0", await OfUserAsync("SELECT count(*) FROM users.password_change_challenges WHERE organization_id = @o AND user_id = @u", userId));
        var hash = await StoredHashAsync(userId);

        var replay = new Browser(_host);
        replay.SetCookie(ForcedCookie, kept);
        replay.SetCookie("__Host-synvro_csrf", CsrfField().Match(html).Groups[1].Value);

        AssertStartsOver(replay, await ChooseAsync(replay, html, returnUrl, "amber-orchard-compass-93"));
        Assert.Equal(hash, await StoredHashAsync(userId));
        Assert.Equal("1", await AllSessionsAsync(userId));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-40")]
    [InlineData("UPDATE users.password_change_challenges SET expires_at = now() - interval '1 second' WHERE user_id = @u")]
    [InlineData("UPDATE users.password_credentials SET changed_at = changed_at + interval '1 second' WHERE user_id = @u")]
    [InlineData("UPDATE users.users SET status = 'Suspended', row_version = row_version + 1 WHERE id = @u")]
    [InlineData("UPDATE users.users SET row_version = row_version + 2 WHERE id = @u")] // suspended and active again
    public async Task The_change_step_is_void_once_it_has_expired_or_the_password_or_the_status_changed(string meanwhile)
    {
        var (browser, userId, _, _, html, returnUrl) = await AtTheForcedStepAsync();
        var hash = await StoredHashAsync(userId);

        await ExecAsync(meanwhile, ("u", userId));

        AssertStartsOver(browser, await ChooseAsync(browser, html, returnUrl, Chosen));
        Assert.Equal(hash, await StoredHashAsync(userId));
        Assert.Equal("0", await AllSessionsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-40")]
    public async Task The_change_step_lasts_five_minutes_and_works_only_on_its_host_in_its_browser()
    {
        var (browser, userId, _, _, html, returnUrl) = await AtTheForcedStepAsync();
        var hash = await StoredHashAsync(userId);
        Assert.Equal("300", await OfUserAsync("SELECT extract(epoch FROM expires_at - created_at)::int::text FROM users.password_change_challenges WHERE organization_id = @o AND user_id = @u", userId));

        var elsewhere = new Browser(_host, "b");
        elsewhere.SetCookie(ForcedCookie, browser.Cookie(ForcedCookie)!);
        elsewhere.SetCookie("__Host-synvro_csrf", CsrfField().Match(html).Groups[1].Value);
        AssertStartsOver(elsewhere, await ChooseAsync(elsewhere, html, returnUrl, Chosen));

        var stranger = new Browser(_host);
        stranger.SetCookie("__Host-synvro_csrf", CsrfField().Match(html).Groups[1].Value);
        AssertStartsOver(stranger, await ChooseAsync(stranger, html, returnUrl, Chosen));

        var forged = await browser.PostAsync(ForcedPath, new Dictionary<string, string> { ["csrf"] = "forged", ["return_url"] = returnUrl, ["password"] = Chosen, ["confirm"] = Chosen });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChooseAsync(browser, html, "https://evil.example/", Chosen)).StatusCode);
        Assert.Equal(hash, await StoredHashAsync(userId));

        // None of these used it up.
        Assert.Equal(HttpStatusCode.Redirect, (await ChooseAsync(browser, html, returnUrl, Chosen)).StatusCode);
        Assert.NotNull(browser.Cookie("__Host-synvro_session"));
    }

    private Task SetPasswordAgeAsync(Guid user, int days) =>
        ExecAsync("UPDATE users.password_credentials SET changed_at = now() - make_interval(days => @d) WHERE user_id = @u", ("d", days), ("u", user));

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-43")]
    [InlineData(90, 91, true)]
    [InlineData(90, 89, false)]
    [InlineData(null, 4000, false)]
    public async Task A_password_older_than_the_expiry_in_force_is_replaced_at_the_next_sign_in(int? expiry, int age, bool asked)
    {
        var username = "aged-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        await SetPasswordAgeAsync(userId, age);
        if (expiry is { } days)
        {
            _passwordPolicy.Expiry[OrgA] = days;
        }

        var (browser, response, html, returnUrl) = await PasswordStepAsync(await CreateSpaAsync(OrgA), username, Pkce().Challenge);

        Assert.Equal(asked ? HttpStatusCode.OK : HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(asked ? "0" : "1", await AllSessionsAsync(userId));
        // Expiry marks nothing: it follows the setting in force at each sign-in.
        Assert.Equal("false", await MarkedAsync(userId));
        if (asked)
        {
            Assert.Contains(ForcedTitle, html, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Redirect, (await ChooseAsync(browser, html, returnUrl, Chosen)).StatusCode);
            var (_, again) = await SignInWithAsync(await CreateSpaAsync(OrgA), username, Chosen);
            Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        }
    }

    private async Task<(Browser Browser, HttpResponseMessage Response)> SignInWithAsync(string clientId, string username, string password)
    {
        var browser = new Browser(_host);
        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
        var html = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var returnUrl = WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value);
        return (browser, await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = password, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(html).Groups[1].Value }));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-43")]
    public async Task Expiry_leaves_open_sessions_and_refresh_token_exchanges_alone()
    {
        var username = "open-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA, "offline_access");
        var (verifier, challenge) = Pkce();
        var browser = new Browser(_host);
        var authorizeUrl = AuthorizeUrl(clientId, challenge).Replace("scope=openid%20profile", "scope=openid%20profile%20offline_access", StringComparison.Ordinal);
        var login = await (await browser.GetAsync((await browser.GetAsync(authorizeUrl)).Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var signedIn = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["return_url"] = WebUtility.HtmlDecode(ReturnField().Match(login).Groups[1].Value), ["csrf"] = CsrfField().Match(login).Groups[1].Value });
        var code = Param((await browser.GetAsync(signedIn.Headers.Location!.OriginalString)).Headers.Location!, "code");
        var exchanged = await browser.TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect });
        var refresh = System.Text.Json.JsonDocument.Parse(await exchanged.Content.ReadAsStringAsync()).RootElement.GetProperty("refresh_token").GetString()!;
        await SetPasswordAgeAsync(userId, 400);
        _passwordPolicy.Expiry[OrgA] = 30;

        var refreshed = await browser.TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId });

        Assert.True(refreshed.IsSuccessStatusCode, await refreshed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/auth/account/security")).StatusCode);
        Assert.StartsWith(Redirect, (await browser.GetAsync(authorizeUrl)).Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-44")]
    public async Task While_the_stored_expiry_is_not_valid_no_password_sign_in_gets_a_session()
    {
        var username = "closed-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        _passwordPolicy.UnreadableExpiry.Add(OrgA);

        var attempt = await Record.ExceptionAsync(async () =>
        {
            var (_, response) = await SignInWithAsync(clientId, username, Password);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        });

        // The test server hands an unhandled failure to its caller; the product's host answers 500.
        Assert.True(attempt is null or InvalidOperationException, attempt?.ToString());
        Assert.Equal("0", await AllSessionsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-40")]
    public void The_change_step_is_under_the_sign_in_pages_rate_limit()
    {
        var route = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == ForcedPath && e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods.Contains("POST"));

        Assert.Equal(AuthPageRateLimit.Policy, route.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
    }
}
