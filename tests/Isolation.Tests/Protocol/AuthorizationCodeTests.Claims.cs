using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>Role, permission and group claims in tokens and userinfo (FR-AZ-001, FR-OID-004), through the real OpenIddict pipeline with module 013 faked.</summary>
public sealed partial class AuthorizationCodeTests
{
    private const string ClaimScope = "openid offline_access roles permissions groups";

    private sealed class ClaimsSource : IClaimsResolver
    {
        public TokenClaims Value { get; set; } = new(["clerk"], ["orders.read", "orders.write"], null, [ClaimScopes.Groups]);

        public Task<TokenClaims> ResolveAsync(Guid organizationId, Guid userId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(organizationId == OrgA && userId == User
                ? new TokenClaims(scopes.Contains("roles") ? Value.Roles : null, scopes.Contains("permissions") ? Value.Permissions : null, scopes.Contains("groups") ? Value.Groups : null, Value.Omitted)
                : new TokenClaims(null, null, null, []));
    }

    private static string[]? ArrayOf(string token, string claim)
    {
        var payload = JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(new JsonWebToken(token).EncodedPayload)).RootElement;
        // Always an array, one value or many: a reader must not have to handle two shapes.
        return payload.TryGetProperty(claim, out var value) ? [.. value.EnumerateArray().Select(v => v.GetString()!)] : null;
    }

    private async Task<JsonElement> ClaimTokensAsync(string scope = ClaimScope)
    {
        var (verifier, challenge) = Pkce();
        return await JsonAsync(await ExchangeAsync(Client(), await CodeAsync(challenge, scope: scope), verifier));
    }

    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-14")]
    public async Task The_login_hint_reaches_the_sign_in_page()
    {
        var (_, challenge) = Pkce();
        var response = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: "&login_hint=ada%40example.com"), withSession: false);

        Assert.Contains("login_hint=ada%40example.com", Query(response.Headers.Location!)["return_url"]!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-18")]
    public async Task Access_and_id_tokens_and_userinfo_carry_the_claims_as_arrays()
    {
        var tokens = await ClaimTokensAsync();
        var access = tokens.GetProperty("access_token").GetString()!;

        foreach (var token in new[] { access, tokens.GetProperty("id_token").GetString()! })
        {
            Assert.Equal(["clerk"], ArrayOf(token, "roles")!);
            Assert.Equal(["orders.read", "orders.write"], ArrayOf(token, "permissions")!);
            Assert.Null(ArrayOf(token, "groups")!);
            Assert.Equal(["groups"], ArrayOf(token, "claims_omitted")!);
        }

        var client = Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        var info = await JsonAsync(await client.GetAsync("/connect/userinfo"));
        Assert.Equal("clerk", Assert.Single(info.GetProperty("roles").EnumerateArray()).GetString());
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-21")]
    public async Task Without_the_scopes_there_are_no_claims()
    {
        _claims.Value = new(["clerk"], ["orders.read"], ["Sales"], []);
        var tokens = await ClaimTokensAsync("openid offline_access groups");
        var access = tokens.GetProperty("access_token").GetString()!;

        Assert.Equal(["Sales"], ArrayOf(access, "groups")!);
        Assert.Null(ArrayOf(access, "roles")!);
        Assert.Null(ArrayOf(access, "permissions")!);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-21")]
    public async Task A_refresh_reads_the_claims_again()
    {
        var tokens = await ClaimTokensAsync();
        _claims.Value = new([], ["orders.read"], null, []);

        var refreshed = await JsonAsync(await Client().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!,
            ["client_id"] = "spa-app",
        })));

        var access = refreshed.GetProperty("access_token").GetString()!;
        Assert.Null(ArrayOf(access, "roles")!);
        Assert.Null(ArrayOf(access, "claims_omitted")!);
        Assert.Equal(["orders.read"], ArrayOf(access, "permissions")!);
    }
}
