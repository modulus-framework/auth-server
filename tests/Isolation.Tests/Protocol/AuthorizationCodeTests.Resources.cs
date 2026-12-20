using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>Resources (audiences) on a person's tokens, owner decision 2026-12-08 (AS-OID-23, AS-OID-24), through the real OpenIddict pipeline with module 008's directory faked.</summary>
public sealed partial class AuthorizationCodeTests
{
    private const string Orders = "https://orders.example";

    /// <summary>Resource <c>https://orders.example</c> owns <c>orders.read</c> in organization A; <see cref="IntrospectionClient"/> is its linked client.</summary>
    private sealed class Resources : IResourceDirectory
    {
        public bool Exists { get; set; } = true;

        public string? IntrospectionClient { get; set; } = "ops-bot";

        public Task<IReadOnlyList<string>> AudiencesForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Exists && organizationId == OrgA && scopes.Contains("orders.read") ? [Orders] : []);

        public Task<bool> MayIntrospectAsync(Guid organizationId, string clientId, IReadOnlyCollection<string> audiences, CancellationToken ct) =>
            Task.FromResult(Exists && organizationId == OrgA && clientId == IntrospectionClient && audiences.Contains(Orders));
    }

    private static IReadOnlyList<string> AudiencesOf(string accessToken)
    {
        var claims = JsonDocument.Parse(Base64UrlEncoder.Decode(accessToken.Split('.')[1])).RootElement;
        return !claims.TryGetProperty("aud", out var aud) ? [] : aud.ValueKind == JsonValueKind.Array ? [.. aud.EnumerateArray().Select(a => a.GetString()!)] : [aud.GetString()!];
    }

    private async Task<(string Access, string Refresh)> OrdersTokensAsync()
    {
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge, "web-app", "openid offline_access orders.read");
        var body = await JsonAsync(await ExchangeAsync(Client(), code, verifier, "web-app", "https://web.example.com/cb", "web-secret"));
        return (body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!);
    }

    [Fact]
    [Trait("FR", "FR-OID-004")]
    [Trait("AS", "AS-OID-23")]
    public async Task A_persons_access_token_is_meant_for_the_resource_owning_its_scope_and_the_audience_is_read_again_at_refresh()
    {
        var (access, refresh) = await OrdersTokensAsync();
        Assert.Equal([Orders], AudiencesOf(access));

        // Without a resource scope: no audience, as before.
        var (plainAccess, _) = await WebTokensAsync();
        Assert.Empty(AudiencesOf(plainAccess));

        _resources.Exists = false;
        var refreshed = await JsonAsync(await RefreshAsync(Client(), refresh, "web-app", "web-secret"));
        Assert.Empty(AudiencesOf(refreshed.GetProperty("access_token").GetString()!));
    }

    [Fact]
    [Trait("FR", "FR-OID-004")]
    [Trait("AS", "AS-OID-23")]
    public async Task An_authorization_request_that_names_a_resource_is_refused_with_invalid_target()
    {
        var (_, challenge) = Pkce();
        var url = AuthorizeUrl("web-app", "https://web.example.com/cb", "openid orders.read", challenge, extra: "&resource=" + Uri.EscapeDataString(Orders));

        var response = await GetAsync(Client(), url, withSession: true);

        Assert.Equal("invalid_target", await ErrorOf(response));
        Assert.Null(response.Headers.Location is { } l ? Query(l)["code"] : null);
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-24")]
    public async Task The_resources_introspection_client_is_told_a_persons_token_is_active_with_its_scopes_until_unlinked()
    {
        var (access, _) = await OrdersTokensAsync();

        var answer = await JsonAsync(await PostAsync(Client(), "/connect/introspect", access, "ops-bot", "bot-secret", "access_token"));
        Assert.True(answer.GetProperty("active").GetBoolean(), answer.ToString());
        Assert.Equal(User.ToString(), answer.GetProperty("sub").GetString());
        Assert.Contains("orders.read", answer.GetProperty("scope").GetString()!.Split(' '));

        // The token's own client is still answered (presenter).
        Assert.True((await JsonAsync(await PostAsync(Client(), "/connect/introspect", access, "web-app", "web-secret", "access_token"))).GetProperty("active").GetBoolean());

        _resources.IntrospectionClient = null;
        Assert.False((await JsonAsync(await PostAsync(Client(), "/connect/introspect", access, "ops-bot", "bot-secret", "access_token"))).GetProperty("active").GetBoolean());
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("AS", "AS-OID-25")]
    public async Task A_token_without_an_audience_is_answered_to_its_own_client_only()
    {
        var (access, _) = await WebTokensAsync();
        Assert.Empty(AudiencesOf(access));

        var other = await JsonAsync(await PostAsync(Client(), "/connect/introspect", access, "ops-bot", "bot-secret", "access_token"));

        Assert.False(other.GetProperty("active").GetBoolean(), other.ToString());
        Assert.False(other.TryGetProperty("sub", out _));
        Assert.True((await JsonAsync(await PostAsync(Client(), "/connect/introspect", access, "web-app", "web-secret", "access_token"))).GetProperty("active").GetBoolean());
    }
}
