using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.IdentityModel.Tokens;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>Claims a granted scope adds to tokens and userinfo (FR-APP-005, FR-OID-004; AS-APP-34, AS-APP-37, AS-OID-06).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private static ScopeClaimDto Fixed(string claim, object value) => new(claim, "constant", Value: JsonSerializer.SerializeToElement(value));

    private static JsonElement PayloadOf(JsonElement tokens, string token) =>
        JsonDocument.Parse(Base64UrlEncoder.Decode(tokens.GetProperty(token).GetString()!.Split('.')[1])).RootElement.Clone();

    private async Task<JsonElement> UserInfoOfAsync(JsonElement tokens)
    {
        using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://a.auth.localhost") };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GetProperty("access_token").GetString()!);
        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("FR", "FR-OID-004")]
    [Trait("AS", "AS-APP-34")]
    [Trait("AS", "AS-OID-06")]
    public async Task A_granted_scope_adds_its_claims_with_their_types_to_the_tokens_and_userinfo()
    {
        var username = "clm-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        await ExecAsync("""UPDATE users.users SET attributes_jsonb = '{"department": "R&D", "level": 3, "remote": true}' WHERE id = @id""", ("id", userId));
        var s = Guid.NewGuid().ToString("N");
        var scope = "hr." + s;
        var made = await InOrgAAsync(bus => bus.SendAsync(new CreateScopeCommand(scope, null, null)
        {
            Claims =
            [
                new("department_" + s, "attribute", "department"), new("level_" + s, "attribute", "level"), new("remote_" + s, "attribute", "remote"),
                new("missing_" + s, "attribute", "never_set"), Fixed("tier_" + s, "gold"), Fixed("quota_" + s, 1.5),
            ],
        }));
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error.Code : null);
        var clientId = await CreateSpaAsync(OrgA, scope, "offline_access");
        var (verifier, challenge) = Pkce();
        var (_, browser) = await SignInAsync(await CreateSpaAsync(OrgA), username, Pkce().Challenge);

        var tokens = await ExchangeAsync(browser, await browser.GetAsync(Url(clientId, challenge, ["openid", "offline_access", scope])), clientId, verifier);

        foreach (var claims in new[] { PayloadOf(tokens, "access_token"), PayloadOf(tokens, "id_token"), await UserInfoOfAsync(tokens) })
        {
            Assert.Equal("R&D", claims.GetProperty("department_" + s).GetString());
            Assert.Equal(3, claims.GetProperty("level_" + s).GetInt32());
            Assert.True(claims.GetProperty("remote_" + s).GetBoolean());
            Assert.Equal("gold", claims.GetProperty("tier_" + s).GetString());
            Assert.Equal(1.5, claims.GetProperty("quota_" + s).GetDouble());
            Assert.False(claims.TryGetProperty("missing_" + s, out _));
        }

        // Read at every issue: a changed attribute is seen at the next refresh.
        await ExecAsync("""UPDATE users.users SET attributes_jsonb = '{"department": "Sales"}' WHERE id = @id""", ("id", userId));
        var refresh = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!, ["client_id"] = clientId });
        var refreshed = JsonDocument.Parse(await refresh.Content.ReadAsStringAsync()).RootElement.Clone();
        var after = PayloadOf(refreshed, "access_token");
        Assert.Equal("Sales", after.GetProperty("department_" + s).GetString());
        Assert.False(after.TryGetProperty("level_" + s, out _));

        // A request that does not ask for the scope gets nothing of it.
        var (verifier2, challenge2) = Pkce();
        var without = await ExchangeAsync(browser, await browser.GetAsync(Url(clientId, challenge2, ["openid"])), clientId, verifier2);
        Assert.False(PayloadOf(without, "access_token").TryGetProperty("tier_" + s, out _));
        Assert.False((await UserInfoOfAsync(without)).TryGetProperty("tier_" + s, out _));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-37")]
    public async Task The_audit_record_of_a_mapping_names_claims_and_attributes_and_no_value()
    {
        var s = Guid.NewGuid().ToString("N");
        var scope = "aud." + s;
        var made = await InOrgAAsync(bus => bus.SendAsync(new CreateScopeCommand(scope, null, null) { Claims = [new("department_" + s, "attribute", "department"), Fixed("tier_" + s, "secret-value-" + s)] }));
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error.Code : null);
        string Data(string action) => "SELECT coalesce((SELECT data_jsonb::text FROM audit.audit_events WHERE organization_id = @o AND action = '" + action + "' AND target_id = @t ORDER BY seq DESC LIMIT 1), '')";

        var created = JsonDocument.Parse(await ScalarAsync(Data("scope.create"), ("o", OrgA), ("t", scope))).RootElement;
        Assert.Equal([$"department_{s}=attribute:department", $"tier_{s}=constant"], created.GetProperty("claims").EnumerateArray().Select(c => c.GetString()!));
        Assert.DoesNotContain("secret-value-", created.GetRawText(), StringComparison.Ordinal);
    }
}
