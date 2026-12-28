using System.Text.RegularExpressions;

namespace Synvro.Modules.AuthFlows.Tests;

/// <summary><c>login_hint</c> of the authorization request fills the username field (FR-AUT-003, AS-AUT-14).</summary>
public sealed partial class LoginPageTests
{
    private async Task<string> UsernameShownAsync(string returnUrl)
    {
        var page = await (await Client().GetAsync("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl))).Content.ReadAsStringAsync();
        return Regex.Match(page, "id=\"username\"[^>]* value=\"([^\"]*)\"").Groups[1].Value;
    }

    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-14")]
    public async Task The_login_hint_of_the_request_fills_the_username_as_text()
    {
        Assert.Equal("ada@example.com", await UsernameShownAsync(ReturnUrl + "&login_hint=ada%40example.com"));
        Assert.Equal("&quot;&gt;&lt;script&gt;", await UsernameShownAsync(ReturnUrl + "&login_hint=%22%3E%3Cscript%3E"));
        Assert.Equal(string.Empty, await UsernameShownAsync(ReturnUrl));
    }

    [Theory]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-14")]
    [InlineData("a%0Ab")]
    [InlineData("a%00b")]
    public async Task A_hint_with_control_characters_is_ignored(string hint) =>
        Assert.Equal(string.Empty, await UsernameShownAsync(ReturnUrl + "&login_hint=" + hint));

    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-14")]
    public async Task A_hint_longer_than_an_identifier_is_ignored() =>
        Assert.Equal(string.Empty, await UsernameShownAsync(ReturnUrl + "&login_hint=" + new string('a', 255)));
}
