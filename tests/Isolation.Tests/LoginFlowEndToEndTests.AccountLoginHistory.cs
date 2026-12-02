using System.Net;
using System.Text.Json;

namespace Synvro.Isolation.Tests;

/// <summary><c>/account/v1/login-history</c> (FR-ACC-001): a person sees their own recent sign-ins and refused attempts, newest first, and nobody else's.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private async Task WrongPasswordAsync(string username)
    {
        var portal = await PortalAsync();
        var browser = new Browser(_host);
        var first = await browser.GetAsync(PortalAuthorizeUrl(portal.ClientId, Pkce().Challenge, "openid account"));
        var page = await (await browser.GetAsync(first.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = "wrong-password-123", ["return_url"] = WebUtility.HtmlDecode(ReturnField().Match(page).Groups[1].Value), ["csrf"] = CsrfField().Match(page).Groups[1].Value });
    }

    [Fact]
    [Trait("FR", "FR-ACC-001")]
    [Trait("AS", "AS-ACC-01")]
    public async Task A_person_sees_their_own_sign_ins_and_refused_attempts_and_nobody_elses()
    {
        var (_, username) = await AccountUserAsync();
        var (_, neighbourName) = await AccountUserAsync();
        await WrongPasswordAsync(username);
        var mine = await SignInThroughPortalAsync(username);
        await SignInThroughPortalAsync(neighbourName);
        await WrongPasswordAsync(neighbourName);

        var read = await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/login-history");

        Assert.Equal(HttpStatusCode.OK, read.Status);
        var items = JsonDocument.Parse(read.Body).RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("success", items[0].GetProperty("outcome").GetString());
        Assert.Contains("pwd", items[0].GetProperty("methods").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("failure", items[1].GetProperty("outcome").GetString());
        Assert.True(items[0].GetProperty("at").GetDateTimeOffset() >= items[1].GetProperty("at").GetDateTimeOffset());
        Assert.DoesNotContain(neighbourName, read.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ip\"", read.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await MfaCallAsync(null, HttpMethod.Get, "/account/v1/login-history")).Status);
    }
}
