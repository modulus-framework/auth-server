using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Isolation.Tests;

public sealed partial class LoginFlowEndToEndTests
{
    private Task<string> OpenSessionsAsync(Guid user) =>
        ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL", ("o", OrgA), ("u", user));

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-03")]
    public async Task With_evict_oldest_a_second_sign_in_ends_the_first_session()
    {
        _sessionPolicy.Limit = new ConcurrentSessionLimit(1, ConcurrentSessionStrategy.EvictOldest);
        var username = "cap-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (_, first) = await SignInAsync(clientId, username, Pkce().Challenge);
        Assert.Equal("1", await OpenSessionsAsync(userId));
        Assert.NotNull(first.Cookie("__Host-synvro_session"));

        var (_, second) = await SignInAsync(clientId, username, Pkce().Challenge);

        Assert.Equal("1", await OpenSessionsAsync(userId)); // the first ended, the second is the one
        Assert.NotNull(second.Cookie("__Host-synvro_session"));
        // The first browser is sent to the login again.
        Assert.StartsWith("/auth/login", (await first.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge))).Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.DoesNotContain("/auth/login", (await second.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge))).Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    [Trait("AS", "AS-SES-03")]
    public async Task With_block_a_second_sign_in_is_refused_after_the_password_and_the_first_stays()
    {
        _sessionPolicy.Limit = new ConcurrentSessionLimit(1, ConcurrentSessionStrategy.Block);
        var username = "cap-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var (_, first) = await SignInAsync(clientId, username, Pkce().Challenge);

        var (browser, response, html, _) = await PasswordStepAsync(clientId, username, Pkce().Challenge);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("You are signed in in too many places.", html, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
        Assert.Equal("1", await OpenSessionsAsync(userId));
        Assert.DoesNotContain("/auth/login", (await first.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge))).Headers.Location!.OriginalString, StringComparison.Ordinal);

        // After signing out of the first place the person can sign in again.
        _sessionPolicy.Limit = null;
        var (_, again) = await SignInAsync(clientId, username, Pkce().Challenge);
        Assert.NotNull(again.Cookie("__Host-synvro_session"));
    }
}
