using Microsoft.IdentityModel.JsonWebTokens;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>The two per-application choices of FR-APP-010: PKCE for a confidential client, and the algorithm that signs ID and logout tokens.</summary>
public sealed partial class AuthorizationCodeTests
{

    private Task<HttpResponseMessage> ExchangeWithSecretAsync(string clientId, string code, string? verifier)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = clientId, ["client_secret"] = "web-secret", ["redirect_uri"] = WebRedirect };
        if (verifier is not null) { form["code_verifier"] = verifier; }
        return Client().PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    private async Task<string> WebCodeAsync(string clientId, string challenge = "")
    {
        var response = await GetAsync(Client(), AuthorizeUrl(clientId, scope: "openid", challenge: challenge, redirect: WebRedirect), withSession: true);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        var code = Query(response.Headers.Location!)["code"];
        Assert.False(string.IsNullOrEmpty(code), response.Headers.Location?.ToString());
        return code!;
    }

    // AS-OID-26: an application registered without PKCE signs in without a challenge, and keeps every PKCE rule once it sends one.
    [Fact]
    [Trait("FR", "FR-OID-006")]
    [Trait("AS", "AS-OID-26")]
    public async Task A_confidential_application_without_the_pkce_requirement_signs_in_without_a_challenge()
    {
        var response = await ExchangeWithSecretAsync("nopkce-app", await WebCodeAsync("nopkce-app"), verifier: null);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.True((await JsonAsync(response)).TryGetProperty("id_token", out _));
    }

    [Fact]
    [Trait("FR", "FR-OID-006")]
    [Trait("AS", "AS-OID-26")]
    public async Task A_challenge_that_was_sent_is_always_verified_and_a_verifier_without_one_is_refused()
    {
        var (verifier, challenge) = Pkce();
        Assert.False((await ExchangeWithSecretAsync("nopkce-app", await WebCodeAsync("nopkce-app", challenge), verifier: null)).IsSuccessStatusCode);
        Assert.False((await ExchangeWithSecretAsync("nopkce-app", await WebCodeAsync("nopkce-app", challenge), Pkce().Verifier)).IsSuccessStatusCode);
        Assert.True((await ExchangeWithSecretAsync("nopkce-app", await WebCodeAsync("nopkce-app", challenge), verifier)).IsSuccessStatusCode);
        Assert.False((await ExchangeWithSecretAsync("nopkce-app", await WebCodeAsync("nopkce-app"), verifier)).IsSuccessStatusCode);

        var plain = await GetAsync(Client(), AuthorizeUrl("nopkce-app", redirect: WebRedirect, scope: "openid", challenge: challenge, method: "plain"), withSession: true);
        Assert.Equal("invalid_request", await ErrorOf(plain));
    }

    [Theory]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-02")]
    [InlineData("web-app")]
    [InlineData("public-nopkce")]
    public async Task Pkce_stays_required_for_others_also_when_a_public_client_claims_not_to_need_it(string clientId)
    {
        var redirect = clientId == "web-app" ? WebRedirect : Redirect;

        var response = await GetAsync(Client(), AuthorizeUrl(clientId, redirect: redirect, scope: "openid"), withSession: true);

        Assert.Equal("invalid_request", await ErrorOf(response));
        Assert.DoesNotContain("code=", response.Headers.Location?.Query ?? string.Empty, StringComparison.Ordinal);
    }

    // AS-OID-27: the application's algorithm signs its ID token, with a key the JWKS publishes; the access token does not change.
    [Theory]
    [Trait("FR", "FR-OID-001")]
    [Trait("AS", "AS-OID-27")]
    [InlineData("rs-app", "RS256")]
    [InlineData("nopkce-app", "ES256")]
    public async Task The_id_token_is_signed_with_the_algorithm_of_the_application(string clientId, string algorithm)
    {
        var (verifier, challenge) = Pkce();
        var response = await ExchangeWithSecretAsync(clientId, await WebCodeAsync(clientId, challenge), verifier);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = await JsonAsync(response);

        var keys = new Microsoft.IdentityModel.Tokens.JsonWebKeySet(await Client().GetStringAsync("/connect/jwks")).Keys;
        var id = new JsonWebToken(body.GetProperty("id_token").GetString());
        Assert.Equal(algorithm, id.Alg);
        var validated = await new JsonWebTokenHandler().ValidateTokenAsync(id.EncodedToken, new Microsoft.IdentityModel.Tokens.TokenValidationParameters
        {
            ValidIssuer = "https://a.auth.localhost/",
            ValidAudience = clientId,
            IssuerSigningKeys = keys,
        });
        Assert.True(validated.IsValid, validated.Exception?.Message);
        Assert.Equal("ES256", new JsonWebToken(body.GetProperty("access_token").GetString()).Alg);
    }

    [Fact]
    [Trait("FR", "FR-OID-007")]
    [Trait("AS", "AS-OID-27")]
    public async Task The_logout_token_is_signed_with_the_algorithm_of_the_application()
    {
        var (verifier, challenge) = Pkce();
        Assert.True((await ExchangeWithSecretAsync("rs-app", await WebCodeAsync("rs-app", challenge), verifier)).IsSuccessStatusCode);

        Assert.True((await Client().PostAsync("/test/revoke-session", null)).IsSuccessStatusCode);

        await using var connection = new Npgsql.NpgsqlConnection(pg.AdminConnectionString);
        await connection.OpenAsync();
        await using var queued = new Npgsql.NpgsqlCommand("SELECT logout_token FROM protocol.backchannel_logout_deliveries WHERE session_id = @s AND client_id = 'rs-app' ORDER BY created_at DESC LIMIT 1", connection);
        queued.Parameters.AddWithValue("s", SessionId);
        Assert.Equal("RS256", new JsonWebToken((string)(await queued.ExecuteScalarAsync())!).Alg);
    }
}
