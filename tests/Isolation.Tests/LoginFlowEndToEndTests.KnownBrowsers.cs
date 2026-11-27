using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Isolation.Tests;

/// <summary>Known browsers through the real sign-in pages (FR-USR-004, gap G-18; spec 004 section 9).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private const string BrowserCookie = "__Host-synvro_browser";

    /// <summary>The password step in a browser that may have been here before.</summary>
    private static async Task<HttpResponseMessage> PostPasswordAsync(Browser browser, string clientId, string username, string password)
    {
        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge) + "&prompt=login");
        var html = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        return await browser.PostAsync("/auth/login", new Dictionary<string, string>
        {
            ["username"] = username, ["password"] = password, ["return_url"] = WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value), ["csrf"] = CsrfField().Match(html).Groups[1].Value,
        });
    }

    private async Task LockFromElsewhereAsync(string clientId, string username)
    {
        var stranger = new Browser(_host);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await PostPasswordAsync(stranger, clientId, username, "wrong-password-000000")).StatusCode);
        }

        Assert.Null(stranger.Cookie(BrowserCookie));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-24")]
    public async Task The_browser_that_signed_in_before_gets_in_while_a_new_one_is_locked_out()
    {
        var username = "kb-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var mine = new Browser(_host);

        var first = await PostPasswordAsync(mine, clientId, username, Password);

        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        var header = Assert.Single(first.Headers.GetValues("Set-Cookie"), h => h.StartsWith(BrowserCookie + "=", StringComparison.Ordinal)).ToLowerInvariant();
        Assert.All(["; secure", "; httponly", "; samesite=strict", "; path=/", "; max-age=7776000"], part => Assert.Contains(part, header, StringComparison.Ordinal));
        Assert.DoesNotContain("domain=", header, StringComparison.Ordinal);
        var kept = mine.Cookie(BrowserCookie);

        await LockFromElsewhereAsync(clientId, username);
        var fresh = new Browser(_host);
        var refused = await PostPasswordAsync(fresh, clientId, username, Password);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("The username or password is incorrect.", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(fresh.Cookie("__Host-synvro_session"));
        Assert.Null(fresh.Cookie(BrowserCookie));

        Assert.Equal(HttpStatusCode.Redirect, (await PostPasswordAsync(mine, clientId, username, Password)).StatusCode);
        Assert.NotNull(mine.Cookie("__Host-synvro_session"));
        Assert.NotEqual(kept, mine.Cookie(BrowserCookie));

        // The cookie alone signs nobody in.
        var thief = new Browser(_host);
        thief.SetCookie(BrowserCookie, mine.Cookie(BrowserCookie)!);
        Assert.StartsWith("/auth/login", (await thief.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge))).Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("FR", "FR-MFA-001")]
    [Trait("AS", "AS-USR-24")]
    public async Task A_browser_is_known_only_once_the_second_step_has_succeeded_and_is_still_asked_for_it()
    {
        var username = "kbm-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var secret = await EnrolTotpAsync(OrgA, userId);
        var clientId = await CreateSpaAsync(OrgA);
        var (browser, response, html, returnUrl) = await PasswordStepAsync(clientId, username, Pkce().Challenge);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(browser.Cookie(BrowserCookie));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.known_browsers WHERE user_id = @u", ("u", userId)));

        var wrong = await SubmitCodeAsync(browser, html, returnUrl, "000000");
        Assert.Null(browser.Cookie(BrowserCookie));
        var right = await SubmitCodeAsync(browser, await wrong.Content.ReadAsStringAsync(), returnUrl, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1));

        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.NotNull(browser.Cookie(BrowserCookie));
        await LockFromElsewhereAsync(clientId, username);
        var again = await PostPasswordAsync(browser, clientId, username, Password);
        Assert.Contains("Verify your sign-in", await again.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-26")]
    public async Task An_administrators_unlock_ends_a_browsers_lock_too_even_when_the_account_is_not_locked()
    {
        var username = "kbu-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var mine = new Browser(_host);
        Assert.Equal(HttpStatusCode.Redirect, (await PostPasswordAsync(mine, clientId, username, Password)).StatusCode);

        async Task<bool> UnlockAsync()
        {
            await using var scope = _host.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")));
            var result = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new UnlockUserCommand(userId, "helped by phone"));
            Assert.True(result.IsSuccess || result.Error.Code == "user.not_locked", result.IsFailure ? result.Error.Code : null);
            return result.IsSuccess;
        }

        Assert.False(await UnlockAsync()); // nothing is locked
        for (var i = 0; i < 5; i++)
        {
            await PostPasswordAsync(mine, clientId, username, "wrong-password-000000");
        }

        Assert.Equal(HttpStatusCode.OK, (await PostPasswordAsync(mine, clientId, username, Password)).StatusCode);

        Assert.True(await UnlockAsync());

        Assert.Equal(HttpStatusCode.Redirect, (await PostPasswordAsync(mine, clientId, username, Password)).StatusCode);
    }
}
