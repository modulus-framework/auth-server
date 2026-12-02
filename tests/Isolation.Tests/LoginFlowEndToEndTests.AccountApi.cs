using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>
/// <c>/account/v1/password:change</c> and the <c>account</c> scope (FR-USR-003, FR-APP-008; AS-USR-46, AS-APP-17), on the real stack. No product client calls it yet: the test is the
/// Account Portal's client.
/// </summary>
public sealed partial class LoginFlowEndToEndTests
{
    private const string AccountPath = "/account/v1/password:change";

    private static string PortalRedirect(string organization) => $"https://{organization}.auth.localhost/account/callback";

    private sealed record Portal(string ClientId, string Secret);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Portal> Portals = new();

    /// <summary>The organization's one Account Portal client, made by the code that provisions it.</summary>
    private async Task<Portal> PortalAsync()
    {
        var secret = string.Empty;
        var port = new PortalClientPort(_host.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var client = await port.EnsurePortalClientAsync(OrgA, "Account portal", [PortalRedirect("a")], (_, issued, _) =>
        {
            secret = issued;
            return Task.CompletedTask;
        }, default);
        return secret.Length > 0 ? Portals[OrgA] = new Portal(client.ClientId, secret) : Portals[OrgA];
    }

    private static string PortalAuthorizeUrl(string clientId, string challenge, string scope) =>
        $"/connect/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(PortalRedirect("a"))}&response_type=code&scope={Uri.EscapeDataString(scope)}&state=st-1&nonce=nn-1&code_challenge={challenge}&code_challenge_method=S256";

    private sealed record Signed(Browser Browser, string AccessToken);

    /// <summary>A refresh token under the session a browser already has, for a client that may have one. The Account Portal client has no <c>offline_access</c>.</summary>
    private static async Task<string> OfflineRefreshTokenAsync(Browser browser, string clientId)
    {
        var (verifier, challenge) = Pkce();
        var url = AuthorizeUrl(clientId, challenge).Replace("scope=openid%20profile", "scope=openid%20offline_access", StringComparison.Ordinal);
        var code = Param((await browser.GetAsync(url)).Headers.Location!, "code");
        var token = await browser.TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect });
        var body = await token.Content.ReadAsStringAsync();
        Assert.True(token.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("refresh_token").GetString()!;
    }

    /// <summary>Signs a user in through the Account Portal client, as its backend will.</summary>
    private async Task<Signed> SignInThroughPortalAsync(string username, string scope = "openid account")
    {
        var portal = await PortalAsync();
        var (verifier, challenge) = Pkce();
        var browser = new Browser(_host);
        var authorize = PortalAuthorizeUrl(portal.ClientId, challenge, scope);
        var first = await browser.GetAsync(authorize);
        Assert.True(first.Headers.Location is not null, first.StatusCode + " " + await first.Content.ReadAsStringAsync());
        var page = await (await browser.GetAsync(first.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var login = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["return_url"] = WebUtility.HtmlDecode(ReturnField().Match(page).Groups[1].Value), ["csrf"] = CsrfField().Match(page).Groups[1].Value });
        var back = await browser.GetAsync(login.Headers.Location!.OriginalString);
        var code = Param(back.Headers.Location!, "code");
        Assert.True(code.Length > 0, back.Headers.Location!.ToString());
        var token = await browser.TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = portal.ClientId, ["client_secret"] = portal.Secret, ["redirect_uri"] = PortalRedirect("a") });
        var body = await token.Content.ReadAsStringAsync();
        Assert.True(token.IsSuccessStatusCode, body);
        var json = JsonDocument.Parse(body).RootElement;
        return new Signed(browser, json.GetProperty("access_token").GetString()!);
    }

    private async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> CallAsync(string? token, object body, string organization = "a")
    {
        var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await client.PostAsJsonAsync(AccountPath, body);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private static object Change(string current = Password, string next = Chosen) => new { currentPassword = current, newPassword = next };

    private async Task<(Guid UserId, string Username)> AccountUserAsync()
    {
        var username = "api-" + Guid.NewGuid().ToString("N")[..8];
        return (await SeedUserAsync(OrgA, username), username);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-46")]
    public async Task The_account_portals_token_changes_the_password_and_keeps_the_session_behind_it()
    {
        var (userId, username) = await AccountUserAsync();
        var (_, other) = await SignInAsync(await CreateSpaAsync(OrgA), username, Pkce().Challenge);
        var mine = await SignInThroughPortalAsync(username);
        var offline = await CreateSpaAsync(OrgA, "offline_access");
        var refreshToken = await OfflineRefreshTokenAsync(mine.Browser, offline);
        var bystander = (await AccountUserAsync()).UserId;
        var bystandersHash = await StoredHashAsync(bystander);

        // Nothing in the body names a user or an organization: what is sent besides the passwords is ignored.
        var done = await CallAsync(mine.AccessToken, new { currentPassword = Password, newPassword = Chosen, userId = bystander, sub = bystander, organizationId = OrgB });

        Assert.True(done.Status == HttpStatusCode.NoContent, done.Status + " " + done.Body);
        Assert.True(await SignsInAsync(username, Chosen));
        Assert.False(await SignsInAsync(username, Password));
        Assert.Equal(bystandersHash, await StoredHashAsync(bystander));
        // The session behind the token stays, under the same cookie; the other one ends, and every refresh token.
        Assert.Equal(HttpStatusCode.OK, (await mine.Browser.GetAsync("/auth/account/security")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/auth/account/security")).StatusCode);
        Assert.Equal("1", await LiveSessionsAsync(userId));
        Assert.False((await mine.Browser.TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = offline })).IsSuccessStatusCode);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'user.password.change' AND actor_id = @u AND target_id = @t", ("o", OrgA), ("u", userId), ("t", userId.ToString())));
        Assert.Equal("1", await ChangeEventsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-46")]
    public async Task A_token_without_the_scope_of_another_client_or_of_a_service_changes_nothing()
    {
        var (userId, username) = await AccountUserAsync();
        var withoutScope = await SignInThroughPortalAsync(username, "openid");
        var spa = await CreateSpaAsync(OrgA);
        var (verifier, challenge) = Pkce();
        var (code, browser) = await SignInAsync(spa, username, challenge);
        var exchanged = await browser.TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = spa, ["redirect_uri"] = Redirect });
        var otherClients = JsonDocument.Parse(await exchanged.Content.ReadAsStringAsync()).RootElement.GetProperty("access_token").GetString()!;
        var hash = await StoredHashAsync(userId);

        foreach (var token in new[] { withoutScope.AccessToken, otherClients })
        {
            var refused = await CallAsync(token, Change());
            Assert.True(refused.Status == HttpStatusCode.Forbidden, refused.Status + " " + refused.Body);
            Assert.Contains("account.forbidden", refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(null, Change())).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync("not-a-token", Change())).Status);
        Assert.Equal(hash, await StoredHashAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-46")]
    public async Task The_token_behind_a_change_keeps_working_until_it_expires_while_its_sessions_refresh_tokens_and_every_other_token_end()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var elsewhere = await SignInThroughPortalAsync(username);
        var offline = await CreateSpaAsync(OrgA, "offline_access");
        var refreshToken = await OfflineRefreshTokenAsync(mine.Browser, offline);

        var done = await CallAsync(mine.AccessToken, new { currentPassword = Password, newPassword = Chosen });
        Assert.True(done.Status == HttpStatusCode.NoContent, done.Status + " " + done.Body);

        // The session behind the change stays: its access token is still good (the rule answers, not the bearer), and its refresh token is gone.
        var again = await CallAsync(mine.AccessToken, new { currentPassword = Chosen, newPassword = Password });
        Assert.True(again.Status == HttpStatusCode.UnprocessableEntity, again.Status + " " + again.Body);
        Assert.Contains("user.password_reused", again.Body, StringComparison.Ordinal);
        Assert.False((await mine.Browser.TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = offline })).IsSuccessStatusCode);
        // Signing out needs the ID token as the hint, so the session's own ID token stays valid too.
        Assert.NotEqual("0", await ScalarAsync("SELECT count(*) FROM protocol.oidc_tokens WHERE organization_id = @o AND subject = @u AND status = 'valid' AND type = 'urn:ietf:params:oauth:token-type:id_token'", ("o", OrgA), ("u", userId.ToString())));
        // Another session of the person is over, token and all.
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(elsewhere.AccessToken, Change())).Status);
        Assert.Equal("1", await LiveSessionsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-46")]
    public async Task A_token_that_carries_the_scope_is_refused_when_its_client_is_not_the_account_portal()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var hash = await StoredHashAsync(userId);

        // The scope is only ever issued to the portal; here the token already has it and the client stops being the portal, so the refusal is the bearer's own check of the client.
        await ExecAsync("UPDATE apps.applications SET system_purpose = NULL WHERE organization_id = @o AND system_purpose = 'account-portal'", ("o", OrgA));

        var refused = await CallAsync(mine.AccessToken, Change());
        Assert.True(refused.Status == HttpStatusCode.Forbidden, refused.Status + " " + refused.Body);
        Assert.Contains("account.forbidden", refused.Body, StringComparison.Ordinal);
        Assert.Equal(hash, await StoredHashAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-46")]
    public async Task A_token_whose_session_is_another_persons_changes_nothing()
    {
        var (userId, username) = await AccountUserAsync();
        var (otherId, otherName) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        await SignInAsync(await CreateSpaAsync(OrgA), otherName, Pkce().Challenge);
        var hash = await StoredHashAsync(userId);
        var othersHash = await StoredHashAsync(otherId);

        // Not reachable through the protocol: the session of the grant is the signer's own. Here the grant is pointed at a live session of someone else, and the bearer must still refuse.
        await ExecAsync("UPDATE protocol.oidc_authorizations SET session_id = (SELECT id FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL LIMIT 1) WHERE organization_id = @o AND subject = @s", ("o", OrgA), ("u", otherId), ("s", userId.ToString()));

        var refused = await CallAsync(mine.AccessToken, Change());
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
        Assert.Equal(hash, await StoredHashAsync(userId));
        Assert.Equal(othersHash, await StoredHashAsync(otherId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-46")]
    public async Task A_token_of_an_ended_session_or_presented_to_another_organization_is_refused()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var hash = await StoredHashAsync(userId);

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(mine.AccessToken, Change(), "b")).Status);

        // Only the session ends here; the token itself is left as it was, so the refusal is for the session.
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<ISessionService>().RevokeAllForUserAsync(OrgA, userId, default));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(mine.AccessToken, Change())).Status);
        Assert.Equal(hash, await StoredHashAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-38")]
    public async Task Through_the_api_a_user_with_an_authenticator_needs_a_token_that_passed_the_second_step()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var hash = await StoredHashAsync(userId);
        await EnrolTotpAsync(OrgA, userId);

        var refused = await CallAsync(mine.AccessToken, Change());

        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Contains("account.second_step_required", refused.Body, StringComparison.Ordinal);
        Assert.Equal(hash, await StoredHashAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-36")]
    [Trait("AS", "AS-USR-37")]
    public async Task Through_the_api_wrong_current_passwords_lock_the_account_and_broken_rules_give_their_codes()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var hash = await StoredHashAsync(userId);

        var weak = await CallAsync(mine.AccessToken, Change(next: "short-one-1"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, weak.Status);
        Assert.Contains("user.password_too_short", weak.Body, StringComparison.Ordinal);
        for (var i = 0; i < 5; i++)
        {
            Assert.Contains("user.current_password_wrong", (await CallAsync(mine.AccessToken, Change("not-the-password-123"))).Body, StringComparison.Ordinal);
        }

        var locked = await CallAsync(mine.AccessToken, Change());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, locked.Status);
        Assert.Contains("user.current_password_wrong", locked.Body, StringComparison.Ordinal);
        // No browser is presented, so the count is the account's.
        Assert.Equal("true", await OfUserAsync("SELECT (locked_until > now())::text FROM users.users WHERE organization_id = @o AND id = @u", userId));
        Assert.Equal(hash, await StoredHashAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-37")]
    public async Task Through_the_api_an_eleventh_attempt_within_a_minute_is_refused_for_that_user_only()
    {
        var (_, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await CallAsync(mine.AccessToken, Change(next: "short-one-1"))).Status);
        }

        var eleventh = await CallAsync(mine.AccessToken, Change());

        Assert.Equal(HttpStatusCode.TooManyRequests, eleventh.Status);
        Assert.True(int.Parse(Assert.Single(eleventh.Response.Headers.GetValues("Retry-After")), System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.True(await SignsInAsync(username, Password));
        // Many users share the backend's address, so one user's attempts are not another's.
        var neighbour = await SignInThroughPortalAsync((await AccountUserAsync()).Username);
        Assert.Equal(HttpStatusCode.NoContent, (await CallAsync(neighbour.AccessToken, Change())).Status);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-17")]
    public async Task No_other_client_is_given_the_account_scope_whatever_is_stored()
    {
        var spa = await CreateSpaAsync(OrgA);
        // As if an application had been stored with the scope before it was reserved.
        await ExecAsync("INSERT INTO apps.application_scopes (application_id, organization_id, scope_name) SELECT id, organization_id, 'account' FROM apps.applications WHERE client_id = @c", ("c", spa));
        var browser = new Browser(_host);
        var url = AuthorizeUrl(spa, Pkce().Challenge).Replace("scope=openid%20profile", "scope=openid%20account", StringComparison.Ordinal);

        var response = await browser.GetAsync(url);

        // This host shows an authorization error in the body; either way no code is sent anywhere.
        Assert.Contains("invalid_scope", (response.Headers.Location?.OriginalString ?? string.Empty) + await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("code=", response.Headers.Location?.OriginalString ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-17")]
    public async Task No_service_client_gets_the_account_scope_the_account_portals_own_included()
    {
        var portal = await PortalAsync();

        var asService = await new Browser(_host).TokenAsync(new() { ["grant_type"] = "client_credentials", ["scope"] = "account", ["client_id"] = portal.ClientId, ["client_secret"] = portal.Secret });
        var body = await asService.Content.ReadAsStringAsync();

        Assert.False(asService.IsSuccessStatusCode, body);
        Assert.DoesNotContain("access_token", body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-17")]
    public async Task The_account_portal_client_is_provisioned_with_the_scope_and_the_migration_gives_it_to_an_existing_one()
    {
        var portal = await PortalAsync();
        var bystander = await CreateSpaAsync(OrgA);
        var scopes = "SELECT count(*) FROM apps.application_scopes s JOIN apps.applications a ON a.id = s.application_id WHERE a.organization_id = @o AND a.client_id = @c AND s.scope_name = 'account'";
        Assert.Equal("1", await ScalarAsync(scopes, ("o", OrgA), ("c", portal.ClientId)));
        await ExecAsync("DELETE FROM apps.application_scopes WHERE scope_name = 'account' AND application_id = (SELECT id FROM apps.applications WHERE organization_id = @o AND client_id = @c)", ("o", OrgA), ("c", portal.ClientId));
        var assembly = typeof(ApplicationsMigrations).Assembly;
        await using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(n => n.EndsWith("0010_account_scope.sql", StringComparison.Ordinal)))!;
        using var reader = new StreamReader(stream);
        var migration = await reader.ReadToEndAsync();

        await ExecAsync(migration);
        await ExecAsync(migration); // safe to meet again

        Assert.Equal("1", await ScalarAsync(scopes, ("o", OrgA), ("c", portal.ClientId)));
        Assert.Equal("0", await ScalarAsync(scopes, ("o", OrgA), ("c", bystander)));
        Assert.Equal("true", await ScalarAsync("SELECT bool_and(relforcerowsecurity)::text FROM pg_class WHERE oid IN ('apps.applications'::regclass, 'apps.application_scopes'::regclass)"));
    }
}
