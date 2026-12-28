using System.Net;

namespace Synvro.Isolation.Tests;

/// <summary><c>acr_values</c> on the real sign-in page: a person with no second factor enrols one (FR-AUT-003, AS-AUT-17).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-17")]
    public async Task A_person_asked_for_two_factors_enrols_at_the_login()
    {
        var username = "acr-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var client = await CreateSpaAsync(OrgA, "offline_access");
        var (_, browser) = await SignInAsync(client, username, Pkce().Challenge);

        var again = await browser.GetAsync(AuthorizeUrl(client, Pkce().Challenge) + "&acr_values=urn%3Asynvro%3Aacr%3Amfa");
        Assert.StartsWith("/auth/login?return_url=", again.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var page = await (await browser.GetAsync(again.Headers.Location.OriginalString)).Content.ReadAsStringAsync();
        var answer = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["csrf"] = CsrfField().Match(page).Groups[1].Value, ["return_url"] = System.Net.WebUtility.HtmlDecode(ReturnField().Match(page).Groups[1].Value) });

        // The enrolment page, not a session: the password alone does not answer the request.
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("<strong>Key</strong>", await answer.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}
