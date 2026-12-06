using System.Net;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>
/// The security baseline's 8 hours for admin sessions, as a limit on admin access counted from the sign-in; the sign-in session keeps serving everything else (owner decision 2026-11-29,
/// spec 011 section 9).
/// </summary>
public sealed partial class AuthorizationCodeTests
{
    private const string WebRedirect = "https://web.example.com/cb";

    private void SignedIn(TimeSpan ago) => _sessions.AuthTime = DateTimeOffset.UtcNow - ago;

    private Task<HttpResponseMessage> AdminAuthorizeAsync(string challenge, string extra = "", string scope = "openid admin") =>
        GetAsync(Client(), AuthorizeUrl("web-app", WebRedirect, scope, challenge, extra: extra), withSession: true);

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-20")]
    public async Task Admin_access_asks_for_a_new_sign_in_once_the_sign_in_is_eight_hours_old()
    {
        SignedIn(TimeSpan.FromHours(8));
        var (_, challenge) = Pkce();

        Assert.Equal("/auth/login", PathOf((await AdminAuthorizeAsync(challenge)).Headers.Location!));
        Assert.Equal("login_required", Query((await AdminAuthorizeAsync(challenge, "&prompt=none")).Headers.Location!)["error"]);

        // The same sign-in session still serves everything that is not admin access, for the same client too.
        Assert.False(string.IsNullOrEmpty(Query((await AdminAuthorizeAsync(challenge, "&prompt=none", "openid profile")).Headers.Location!)["code"]));
        await CodeAsync(challenge);
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-20")]
    public async Task An_admin_access_token_never_outlives_the_eight_hours()
    {
        SignedIn(TimeSpan.FromHours(8) - TimeSpan.FromMinutes(2));
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, "web-app", "openid admin offline_access");

        var body = await JsonAsync(await ExchangeAsync(Client(), code, verifier, "web-app", WebRedirect, "web-secret"));

        Assert.InRange(body.GetProperty("expires_in").GetInt32(), 1, 120);
        var token = new JsonWebToken(body.GetProperty("access_token").GetString()!);
        Assert.True(token.ValidTo <= (_sessions.AuthTime + TimeSpan.FromHours(8)).UtcDateTime, $"valid to {token.ValidTo:O}");

        var refreshed = await JsonAsync(await RefreshAsync(Client(), body.GetProperty("refresh_token").GetString()!, "web-app", "web-secret"));
        Assert.InRange(refreshed.GetProperty("expires_in").GetInt32(), 1, 120);
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-20")]
    public async Task A_recent_sign_in_and_a_token_without_admin_access_keep_the_usual_token_lifetime()
    {
        SignedIn(TimeSpan.FromHours(1));
        var (verifier, challenge) = Pkce();
        var admin = await JsonAsync(await ExchangeAsync(Client(), await CodeAsync(challenge, "web-app", "openid admin"), verifier, "web-app", WebRedirect, "web-secret"));
        Assert.InRange(admin.GetProperty("expires_in").GetInt32(), 590, 600);

        SignedIn(TimeSpan.FromHours(30));
        var ordinary = await JsonAsync(await ExchangeAsync(Client(), await CodeAsync(challenge), verifier));
        Assert.InRange(ordinary.GetProperty("expires_in").GetInt32(), 590, 600);
    }

    [Theory]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-20")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_admin_code_or_refresh_token_is_not_exchanged_after_the_eight_hours(bool refreshing)
    {
        // The grant records the sign-in's time: it is issued while allowed and exchanged after the limit has passed.
        SignedIn(TimeSpan.FromHours(8) - TimeSpan.FromSeconds(10));
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, "web-app", "openid admin offline_access");
        string? refresh = null;
        if (refreshing)
        {
            refresh = (await JsonAsync(await ExchangeAsync(Client(), code, verifier, "web-app", WebRedirect, "web-secret"))).GetProperty("refresh_token").GetString();
        }

        // Past the limit, and still within the 60 seconds the code itself lasts.
        _clock.Ahead = TimeSpan.FromSeconds(20);
        var response = refreshing
            ? await RefreshAsync(Client(), refresh!, "web-app", "web-secret")
            : await ExchangeAsync(Client(), code, verifier, "web-app", WebRedirect, "web-secret");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_grant", await ErrorOf(response));
        Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // Suspending a user revokes their tokens. The admin API must honour that at once, not only when the access token expires.
    [Fact]
    [Trait("FR", "FR-OID-007")]
    [Trait("AS", "AS-OID-10")]
    public async Task The_admin_api_refuses_a_persons_token_once_their_tokens_are_revoked()
    {
        SignedIn(TimeSpan.FromMinutes(1));
        var person = await AdminTokenAsync();
        Assert.Equal(HttpStatusCode.OK, (await Client().SendAsync(Ping(person))).StatusCode);

        Assert.True((await JsonAsync(await Client().PostAsync("/test/revoke-user", null))).GetInt32() >= 1);

        var refused = await Client().SendAsync(Ping(person));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        await AssertInvalidTokenProblemAsync(refused);
    }

    [Theory]
    [Trait("FR", "FR-API-002")]
    [Trait("AS", "AS-API-02")]
    [InlineData("not-a-token")]
    [InlineData("bad-signature")]
    [InlineData("expired")]
    [InlineData("two words")]
    public async Task The_admin_api_answers_an_unusable_bearer_token_with_a_problem(string kind)
    {
        SignedIn(TimeSpan.FromMinutes(1));
        if (kind == "expired")
        {
            _accessTokenLifetime = TimeSpan.FromSeconds(1);
        }

        var token = kind switch
        {
            "bad-signature" => Tampered(await AdminTokenAsync()),
            "expired" => await AdminTokenAsync(),
            _ => kind,
        };
        if (kind == "expired")
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
        }

        var request = Ping(null);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

        await AssertInvalidTokenProblemAsync(await Client().SendAsync(request));
    }

    // The middle of the signature: the last character can differ only in bits the decoder ignores.
    private static string Tampered(string token)
    {
        var at = token.Length - 20;
        return token[..at] + (token[at] == 'A' ? 'B' : 'A') + token[(at + 1)..];
    }

    private static async Task AssertInvalidTokenProblemAsync(HttpResponseMessage refused)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);
        Assert.Equal("auth.invalid_token", (await JsonAsync(refused)).GetProperty("code").GetString());
        Assert.StartsWith("Bearer", refused.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-20")]
    public async Task The_admin_api_refuses_a_persons_token_after_the_eight_hours_and_not_a_machine_clients()
    {
        SignedIn(TimeSpan.FromHours(7));
        // A token that outlives the limit, as one issued before this rule could.
        _accessTokenLifetime = TimeSpan.FromHours(3);
        var person = await AdminTokenAsync();
        var bot = (await JsonAsync(await Client().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = "ops-bot", ["client_secret"] = "bot-secret", ["scope"] = "admin",
        })))).GetProperty("access_token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await Client().SendAsync(Ping(person))).StatusCode);

        // The token itself is still valid: the admin API judges the age of the sign-in too.
        _clock.Ahead = TimeSpan.FromHours(1);

        var refused = await Client().SendAsync(Ping(person));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal("auth.invalid_token", (await JsonAsync(refused)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Client().SendAsync(Ping(bot))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-24")]
    public async Task An_admin_token_of_a_sign_in_before_the_organization_signed_everyone_out_is_refused()
    {
        SignedIn(TimeSpan.FromMinutes(10));
        var token = await AdminTokenAsync();
        Assert.True((await Client().SendAsync(Ping(token))).IsSuccessStatusCode);

        _sessions.SignedOutAt = DateTimeOffset.UtcNow.AddMinutes(-5); // after that sign-in
        var refused = await Client().SendAsync(Ping(token));

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("auth.invalid_token", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        _sessions.SignedOutAt = DateTimeOffset.UtcNow.AddMinutes(-15); // before it: the sign-in came after the sign-out
        Assert.True((await Client().SendAsync(Ping(token))).IsSuccessStatusCode);
    }
}
