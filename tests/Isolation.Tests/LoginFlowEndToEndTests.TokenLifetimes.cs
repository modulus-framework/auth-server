using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>Token lifetimes of an organization and an application (FR-OID-005, FR-APP-004; AS-OID-07).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private sealed class OrgLifetimes : IOrganizationTokenPolicy
    {
        public TokenLifetimes Chosen { get; set; } = TokenLifetimes.None;

        public Task<TokenLifetimes> ReadAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(organizationId == OrgA ? Chosen : TokenLifetimes.None);
    }

    private readonly OrgLifetimes _tokenPolicy = new();

    private static double MinutesOf(JsonElement tokens, string name)
    {
        var jwt = new JsonWebToken(tokens.GetProperty(name).GetString()!);
        return Math.Round((jwt.ValidTo - jwt.IssuedAt).TotalMinutes);
    }

    private async Task<double> RefreshMinutesAsync(Guid userId) =>
        Math.Round(double.Parse(
            await ScalarAsync("SELECT extract(epoch FROM expiration_date - creation_date) / 60 FROM protocol.oidc_tokens WHERE subject = @s AND type LIKE '%refresh_token' AND status = 'valid' ORDER BY creation_date DESC LIMIT 1", ("s", userId.ToString())),
            System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    [Trait("FR", "FR-OID-005")]
    [Trait("FR", "FR-APP-004")]
    [Trait("AS", "AS-OID-07")]
    public async Task Tokens_live_the_shorter_of_the_organizations_and_the_applications_choice_at_every_issue()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var (clientId, app) = await CreateAppWithScopesAsync(firstParty: true);
        string[] asked = ["openid", "offline_access"];

        // Nothing chosen: the platform's lifetimes.
        var (verifier, challenge) = Pkce();
        var tokens = await ExchangeAsync(browser, await browser.GetAsync(Url(clientId, challenge, asked)), clientId, verifier);
        Assert.Equal(10, MinutesOf(tokens, "access_token"));
        Assert.Equal(30 * 24 * 60, await RefreshMinutesAsync(userId));

        async Task<JsonElement> RefreshAsync(JsonElement previous)
        {
            var response = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = previous.GetProperty("refresh_token").GetString()!, ["client_id"] = clientId });
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            return JsonDocument.Parse(body).RootElement.Clone();
        }

        try
        {
            // The organization shortens; the next issue follows.
            _tokenPolicy.Chosen = new TokenLifetimes(8, 7, 600);
            tokens = await RefreshAsync(tokens);
            Assert.Equal((8, 7, 600), (MinutesOf(tokens, "access_token"), MinutesOf(tokens, "id_token"), await RefreshMinutesAsync(userId)));

            // The application may not go above the organization.
            var above = await InOrgAAsync(bus => bus.SendAsync(new SetApplicationTokenPolicyCommand(app, new TokenLifetimesDto(9))));
            Assert.Equal("application.token_lifetime_above_organization", above.Error.Code);
            var below = await InOrgAAsync(bus => bus.SendAsync(new SetApplicationTokenPolicyCommand(app, new TokenLifetimesDto(AccessTokenMinutes: 2, RefreshTokenMinutes: 60))));
            Assert.True(below.IsSuccess, below.IsFailure ? below.Error.Code : null);
            tokens = await RefreshAsync(tokens);
            Assert.Equal((2, 7, 60), (MinutesOf(tokens, "access_token"), MinutesOf(tokens, "id_token"), await RefreshMinutesAsync(userId)));

            // The organization goes below the application's value afterwards: the shorter holds.
            _tokenPolicy.Chosen = new TokenLifetimes(1);
            tokens = await RefreshAsync(tokens);
            Assert.Equal(1, MinutesOf(tokens, "access_token"));

            // Both choices removed: nothing is carried over from the earlier refresh token.
            _tokenPolicy.Chosen = TokenLifetimes.None;
            Assert.True((await InOrgAAsync(bus => bus.SendAsync(new SetApplicationTokenPolicyCommand(app, new TokenLifetimesDto())))).IsSuccess);
            tokens = await RefreshAsync(tokens);
            Assert.Equal((10, 30 * 24 * 60), (MinutesOf(tokens, "access_token"), await RefreshMinutesAsync(userId)));
        }
        finally
        {
            _tokenPolicy.Chosen = TokenLifetimes.None;
        }
    }
}
