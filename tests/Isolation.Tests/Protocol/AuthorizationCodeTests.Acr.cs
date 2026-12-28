using Microsoft.IdentityModel.JsonWebTokens;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary><c>acr_values</c> and the <c>acr</c> claim (FR-AUT-002, FR-AUT-003, AS-AUT-15, AS-AUT-16).</summary>
public sealed partial class AuthorizationCodeTests
{
    private static string AcrExtra(params string[] values) => "&acr_values=" + Uri.EscapeDataString(string.Join(' ', values));

    [Fact]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-15")]
    public async Task Asking_for_two_factors_sends_a_password_session_to_the_login()
    {
        var (_, challenge) = Pkce();

        var response = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: AcrExtra(AcrValues.MultiFactor)), withSession: true);
        var silent = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: AcrExtra(AcrValues.MultiFactor) + "&prompt=none"), withSession: true);

        Assert.Equal("/auth/login", PathOf(response.Headers.Location!));
        Assert.Contains("acr_values=", Query(response.Headers.Location!)["return_url"]!, StringComparison.Ordinal);
        Assert.Equal("login_required", Query(silent.Headers.Location!)["error"]);
    }

    [Theory]
    [Trait("FR", "FR-AUT-003")]
    [Trait("AS", "AS-AUT-15")]
    [InlineData("urn:synvro:acr:sf urn:synvro:acr:mfa")]
    [InlineData("urn:example:unknown")]
    public async Task A_password_session_is_enough_when_that_is_preferred_or_nothing_known_is_asked(string values)
    {
        var (_, challenge) = Pkce();

        var response = await GetAsync(Client(), AuthorizeUrl(challenge: challenge, extra: AcrExtra(values)), withSession: true);

        Assert.False(string.IsNullOrEmpty(Query(response.Headers.Location!)["code"]));
    }

    [Theory]
    [Trait("FR", "FR-AUT-002")]
    [Trait("AS", "AS-AUT-16")]
    [InlineData(new[] { "pwd" }, "urn:synvro:acr:sf")]
    [InlineData(new[] { "pwd", "otp", "mfa" }, "urn:synvro:acr:mfa")]
    public async Task The_tokens_say_how_strong_the_sign_in_was(string[] amr, string expected)
    {
        _sessions.Amr = amr;

        var tokens = await ClaimTokensAsync("openid offline_access");

        foreach (var name in new[] { "access_token", "id_token" })
        {
            Assert.Equal(expected, new JsonWebToken(tokens.GetProperty(name).GetString()!).GetClaim("acr").Value);
        }
    }
}
