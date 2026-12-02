using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.AuthFlows.Api;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>A signed-in user changes their own password on the account security page, on the real stack (FR-USR-003; owner decisions 2026-12-01).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private const string Chosen = "violet-harbour-lantern-47";
    private const string ChangePath = "/auth/account/security/password";
    private const string WrongCurrent = "The current password is not correct";

    private Task<string> OfUserAsync(string sql, Guid user) => ScalarAsync(sql, ("o", OrgA), ("u", user));

    private Task<string> StoredHashAsync(Guid user) => OfUserAsync("SELECT hash FROM users.password_credentials WHERE organization_id = @o AND user_id = @u", user);

    private Task<string> LiveSessionsAsync(Guid user) => OfUserAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL", user);

    private Task<string> ChangeEventsAsync(Guid user) =>
        ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.password_changed' AND payload->'data'->>'UserId' = @u", ("o", OrgA), ("u", user.ToString()));

    private static async Task<(System.Net.HttpStatusCode Status, string Html)> ChangeAsync(Browser browser, string current, string next, string? repeat = null)
    {
        var overview = await (await browser.GetAsync("/auth/account/security")).Content.ReadAsStringAsync();
        var response = await PostSecurityAsync(browser, "password", overview, new() { ["current"] = current, ["password"] = next, ["confirm"] = repeat ?? next });
        return (response.StatusCode, System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    private async Task<bool> SignsInAsync(string username, string password) =>
        (await new PasswordAuthenticator(new PostgresLoginStore(pg.App), _host.Services.GetRequiredService<IPasswordHasher>(), TimeProvider.System)
            .AuthenticateAsync(OrgA, username, password, null, default)).IsSuccess;

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-35")]
    public async Task A_signed_in_user_changes_their_password_and_only_that_session_stays()
    {
        var username = "chg-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (verifier, challenge) = Pkce();
        var (_, other) = await SignInAsync(clientId, username, Pkce().Challenge);
        var (code, mine) = await SignInAsync(clientId, username, challenge);
        Assert.True((await mine.TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect })).IsSuccessStatusCode);
        await ExecAsync(
            "INSERT INTO users.password_reset_tokens (id, organization_id, user_id, token_hash, created_at, expires_at) VALUES (gen_random_uuid(), @o, @u, sha256(convert_to(@t, 'UTF8')), now(), now() + interval '1 hour')",
            ("o", OrgA), ("u", userId), ("t", username));
        var before = mine.Cookie("__Host-synvro_session")!;
        var validTokens = "SELECT count(*) FROM protocol.oidc_tokens WHERE organization_id = @o AND subject = @u AND status = 'valid'";
        Assert.NotEqual("0", await ScalarAsync(validTokens, ("o", OrgA), ("u", userId.ToString())));

        var (status, html) = await ChangeAsync(mine, Password, Chosen);

        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        Assert.Contains("Your password was changed", html, StringComparison.Ordinal);
        var after = mine.Cookie("__Host-synvro_session")!;
        Assert.NotEqual(before, after);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await mine.GetAsync("/auth/account/security")).StatusCode);
        mine.SetCookie("__Host-synvro_session", before);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await mine.GetAsync("/auth/account/security")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await other.GetAsync("/auth/account/security")).StatusCode);
        Assert.Equal("1", await LiveSessionsAsync(userId));
        // What the session that made the change holds stays good until it expires (its access and ID token); nothing that could make new tokens does, and nothing of any other session.
        Assert.Equal("0", await ScalarAsync(validTokens + " AND type NOT IN ('urn:ietf:params:oauth:token-type:access_token', 'urn:ietf:params:oauth:token-type:id_token')", ("o", OrgA), ("u", userId.ToString())));
        Assert.NotEqual("0", await ScalarAsync(validTokens, ("o", OrgA), ("u", userId.ToString())));
        Assert.Equal("0", await OfUserAsync("SELECT count(*) FROM users.password_reset_tokens WHERE organization_id = @o AND user_id = @u AND used_at IS NULL", userId));
        Assert.Equal("0", await OfUserAsync("SELECT count(*) FROM users.known_browsers WHERE organization_id = @o AND user_id = @u", userId));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'user.password.change' AND actor_id = @u AND target_id = @t", ("o", OrgA), ("u", userId), ("t", userId.ToString())));
        Assert.Equal("1", await ChangeEventsAsync(userId));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND (position(@a in payload::text) > 0 OR position(@b in payload::text) > 0)", ("o", OrgA), ("a", Password), ("b", Chosen)));
        Assert.True(await SignsInAsync(username, Chosen));
        Assert.False(await SignsInAsync(username, Password));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-36")]
    [InlineData("short-one-1", null, "The password must have at least")]
    [InlineData(Password, null, "used this password recently")]
    [InlineData(Chosen, "violet-harbour-lantern-48", "do not match")]
    public async Task A_refused_new_password_changes_nothing_and_ends_no_session(string next, string? repeat, string message)
    {
        var (browser, userId, username) = await SignedInAsync();
        var (_, other) = await SignInAsync(await CreateSpaAsync(OrgA), username, Pkce().Challenge);
        var hash = await StoredHashAsync(userId);
        var cookie = browser.Cookie("__Host-synvro_session");

        var (status, html) = await ChangeAsync(browser, Password, next, repeat);

        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        Assert.Contains(message, html, StringComparison.Ordinal);
        Assert.Equal(hash, await StoredHashAsync(userId));
        Assert.Equal(cookie, browser.Cookie("__Host-synvro_session"));
        Assert.Equal("2", await LiveSessionsAsync(userId));
        Assert.Equal(System.Net.HttpStatusCode.OK, (await other.GetAsync("/auth/account/security")).StatusCode);
        Assert.Equal("0", await ChangeEventsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-37")]
    public async Task Five_wrong_current_passwords_lock_and_then_the_right_one_is_refused_with_the_same_answer()
    {
        // The signed-in browser is known for the account, so the count is its own.
        var (browser, userId, _) = await SignedInAsync();
        var hash = await StoredHashAsync(userId);

        var wrong = string.Empty;
        for (var i = 0; i < 5; i++)
        {
            wrong = (await ChangeAsync(browser, "not-the-password-123", Chosen)).Html;
        }

        var locked = (await ChangeAsync(browser, Password, Chosen)).Html;

        Assert.Contains(WrongCurrent, wrong, StringComparison.Ordinal);
        Assert.Contains(WrongCurrent, locked, StringComparison.Ordinal);
        Assert.Equal(hash, await StoredHashAsync(userId));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.locked' AND payload->'data'->>'UserId' = @u", ("o", OrgA), ("u", userId.ToString())));
        Assert.Equal("1", await OfUserAsync("SELECT count(*) FROM users.known_browsers WHERE organization_id = @o AND user_id = @u AND locked_until > now()", userId));
        Assert.Equal("0", await ChangeEventsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-37")]
    public async Task Without_a_known_browser_wrong_current_passwords_count_against_the_account()
    {
        var (browser, userId, _) = await SignedInAsync();
        await ExecAsync("DELETE FROM users.known_browsers WHERE user_id = @u", ("u", userId));

        for (var i = 0; i < 5; i++)
        {
            await ChangeAsync(browser, "not-the-password-123", Chosen);
        }

        Assert.Equal("true", await OfUserAsync("SELECT (locked_until > now())::text FROM users.users WHERE organization_id = @o AND id = @u", userId));
        Assert.Contains(WrongCurrent, (await ChangeAsync(browser, Password, Chosen)).Html, StringComparison.Ordinal);
        Assert.Equal("0", await ChangeEventsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-37")]
    public void The_change_form_is_under_the_sign_in_pages_rate_limit()
    {
        var route = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == ChangePath);

        Assert.Equal(AuthPageRateLimit.Policy, route.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-38")]
    public async Task A_session_without_the_second_step_cannot_change_the_password_of_a_user_with_an_authenticator()
    {
        var (browser, userId, _) = await SignedInAsync();
        await EnrolTotpAsync(OrgA, userId);
        var hash = await StoredHashAsync(userId);

        var (_, html) = await ChangeAsync(browser, Password, Chosen);

        Assert.Contains("Sign in again with your authenticator", html, StringComparison.Ordinal);
        Assert.Equal(hash, await StoredHashAsync(userId));
        Assert.Equal("0", await ChangeEventsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-38")]
    public async Task The_change_form_needs_a_session_of_this_organization_and_its_anti_forgery_value()
    {
        var (browser, userId, _) = await SignedInAsync();
        var hash = await StoredHashAsync(userId);
        var fields = new Dictionary<string, string> { ["current"] = Password, ["password"] = Chosen, ["confirm"] = Chosen };

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await browser.PostAsync(ChangePath, new Dictionary<string, string>(fields) { ["csrf"] = "forged" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await new Browser(_host).PostAsync(ChangePath, new Dictionary<string, string>(fields) { ["csrf"] = "x" })).StatusCode);
        var elsewhere = new Browser(_host, "b");
        elsewhere.SetCookie("__Host-synvro_session", browser.Cookie("__Host-synvro_session")!);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await elsewhere.PostAsync(ChangePath, new Dictionary<string, string>(fields) { ["csrf"] = "x" })).StatusCode);

        Assert.Equal(hash, await StoredHashAsync(userId));
    }
}
