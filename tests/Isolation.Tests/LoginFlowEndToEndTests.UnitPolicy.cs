using System.Net;
using Synvro.Modules.UnitsGroups.Application;

namespace Synvro.Isolation.Tests;

/// <summary>A unit's MFA rule on the real sign-in, authorization and token endpoints (FR-ORG-005, AS-ORG-07).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    [Fact]
    [Trait("FR", "FR-ORG-005")]
    [Trait("AS", "AS-ORG-07")]
    public async Task A_unit_that_requires_mfa_ends_password_only_grants_and_asks_at_the_next_sign_in()
    {
        var username = "mfa-" + Guid.NewGuid().ToString("N")[..8];
        var user = await SeedUserAsync(OrgA, username);
        var client = await CreateSpaAsync(OrgA, "offline_access");
        var (_, browser) = await SignInAsync(client, username, Pkce().Challenge);
        var (verifier, challenge) = Pkce();
        var back = await browser.GetAsync(AuthorizeUrl(client, challenge).Replace("openid%20profile", "openid%20profile%20offline_access", StringComparison.Ordinal));
        var token = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = Param(back.Headers.Location!, "code"), ["code_verifier"] = verifier, ["client_id"] = client, ["redirect_uri"] = Redirect });
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        using var tokens = System.Text.Json.JsonDocument.Parse(await token.Content.ReadAsStringAsync());
        var refresh = tokens.RootElement.GetProperty("refresh_token").GetString()!;

        // The rule is on the unit above; the person is a member of the one below.
        var top = await OkAsync(OrgA, new CreateUnitCommand(null, "Top " + username));
        var below = await OkAsync(OrgA, new CreateUnitCommand(top.Id, "Below " + username));
        await OkAsync(OrgA, new AddUnitMemberCommand(below.Id, user, "member"));
        await OkAsync(OrgA, new SetUnitPolicyCommand(top.Id, true));

        var refused = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = client });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("invalid_grant", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var again = await browser.GetAsync(AuthorizeUrl(client, Pkce().Challenge));
        Assert.StartsWith("/auth/login?return_url=", again.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var page = await (await browser.GetAsync(again.Headers.Location.OriginalString)).Content.ReadAsStringAsync();
        var answer = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["csrf"] = CsrfField().Match(page).Groups[1].Value, ["return_url"] = System.Net.WebUtility.HtmlDecode(ReturnField().Match(page).Groups[1].Value) });
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("<strong>Key</strong>", await answer.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var silent = await browser.GetAsync(AuthorizeUrl(client, Pkce().Challenge) + "&prompt=none");
        Assert.Contains("error=login_required", silent.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-ORG-005")]
    public async Task A_unit_policy_takes_only_what_is_enforced()
    {
        var unit = await OkAsync(OrgA, new CreateUnitCommand(null, "Policy " + Guid.NewGuid().ToString("N")[..8]));
        Assert.Equal("unit.policy_not_supported", (await SendAsync(OrgA, new SetUnitPolicyCommand(unit.Id, true, 30))).Error.Code);
        Assert.Equal("unit.policy_not_supported", (await SendAsync(OrgA, new SetUnitPolicyCommand(unit.Id, true, null, ["pwd"]))).Error.Code);
        Assert.False((await OkAsync(OrgA, new SetUnitPolicyCommand(unit.Id, false))).MfaRequired);
    }
}
