using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Applications.Application;

namespace Synvro.Isolation.Tests;

/// <summary>Scopes flagged "consent required" (FR-APP-005, FR-CNS-002; AS-APP-09, AS-CNS-06 to AS-CNS-08).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private async Task<T> InOrgAAsync<T>(Func<ICommandBus, Task<T>> send)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "x", new Uri("https://a.auth.localhost/")));
        return await send(scope.ServiceProvider.GetRequiredService<ICommandBus>());
    }

    private async Task<string> RegisterScopeAsync(bool consentRequired)
    {
        var name = "payroll." + Guid.NewGuid().ToString("N");
        var made = await InOrgAAsync(bus => bus.SendAsync(new CreateScopeCommand(name, "Read your payslips", null) { ConsentRequired = consentRequired }));
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error.Code : null);
        return name;
    }

    private async Task RequireConsentAsync(string name)
    {
        var changed = await InOrgAAsync(bus => bus.SendAsync(new UpdateScopeCommand(name, null, null, null, 1) { ConsentRequired = true }));
        Assert.True(changed.IsSuccess, changed.IsFailure ? changed.Error.Code : null);
    }

    private async Task<(string ClientId, Guid Id)> CreateAppWithScopesAsync(bool firstParty, params string[] custom)
    {
        var created = await InOrgAAsync(bus => bus.SendAsync(new CreateApplicationCommand("Payroll", "spa", [Redirect], ["openid", "profile", "offline_access", .. custom], null, false, null, FirstParty: firstParty)));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return (created.Value.Application.ClientId, created.Value.Application.Id);
    }

    private static string[] ScopesOf(System.Text.Json.JsonElement tokens) =>
        [.. new JsonWebToken(tokens.GetProperty("access_token").GetString()!).Claims.Where(c => c.Type == "scope").SelectMany(c => c.Value.Split(' ')).Order(StringComparer.Ordinal)];

    private static void AssertCode(HttpResponseMessage authorize)
    {
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        Assert.StartsWith(Redirect, authorize.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.NotEmpty(Param(authorize.Headers.Location!, "code"));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-APP-09")]
    [Trait("AS", "AS-CNS-06")]
    public async Task A_consent_required_scope_is_asked_even_in_implicit_mode_and_then_remembered()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var payroll = await RegisterScopeAsync(consentRequired: true);
        var (clientId, app) = await CreateAppWithScopesAsync(firstParty: true, payroll);
        var (verifier, challenge) = Pkce();
        string[] asked = ["openid", "profile", payroll];

        var none = await browser.GetAsync(Url(clientId, challenge, asked, "none"));
        Assert.Equal("consent_required", Param(none.Headers.Location!, "error"));
        Assert.Equal(string.Empty, await GrantedAsync(userId, app));

        var (html, returnUrl, offered) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, challenge, asked)));
        Assert.Equal([payroll], offered);
        var decided = await DecideAsync(browser, html, returnUrl, "allow", payroll);
        var tokens = await ExchangeAsync(browser, await browser.GetAsync(decided.Headers.Location!.OriginalString), clientId, verifier);

        Assert.Equal(["openid", payroll, "profile"], ScopesOf(tokens));
        Assert.Equal($"openid {payroll} profile", await GrantedAsync(userId, app));
        AssertCode(await browser.GetAsync(Url(clientId, Pkce().Challenge, asked)));

        // prompt=consent puts the flagged scope to the person again, also in implicit mode.
        var (_, _, again) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, asked, "consent")));
        Assert.Equal([payroll], again);
    }

    [Fact]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-CNS-07")]
    public async Task A_refused_consent_required_scope_is_left_out_of_the_tokens_and_asked_again()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var payroll = await RegisterScopeAsync(consentRequired: true);
        var (clientId, app) = await CreateAppWithScopesAsync(firstParty: true, payroll);
        var (verifier, challenge) = Pkce();
        string[] asked = ["openid", "profile", payroll];

        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, challenge, asked)));
        var decided = await DecideAsync(browser, html, returnUrl, "allow"); // unticked
        var tokens = await ExchangeAsync(browser, await browser.GetAsync(decided.Headers.Location!.OriginalString), clientId, verifier);

        Assert.Equal(["openid", "profile"], ScopesOf(tokens));
        Assert.Equal("openid profile", await GrantedAsync(userId, app));
        var (_, _, again) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, asked)));
        Assert.Equal([payroll], again);
    }

    [Fact]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-CNS-08")]
    public async Task A_silently_recorded_consent_is_no_approval_and_setting_the_flag_leaves_refresh_tokens()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var payroll = await RegisterScopeAsync(consentRequired: false);
        var (clientId, app) = await CreateAppWithScopesAsync(firstParty: true, payroll);
        var (verifier, challenge) = Pkce();
        string[] asked = ["openid", "offline_access", payroll];
        var tokens = await ExchangeAsync(browser, await browser.GetAsync(Url(clientId, challenge, asked)), clientId, verifier);
        Assert.Contains(payroll, await GrantedAsync(userId, app), StringComparison.Ordinal);

        await RequireConsentAsync(payroll);

        var refreshed = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!, ["client_id"] = clientId });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var (_, _, offered) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, asked)));
        Assert.Equal([payroll], offered);
        var none = await browser.GetAsync(Url(clientId, Pkce().Challenge, asked, "none"));
        Assert.Equal("consent_required", Param(none.Headers.Location!, "error"));
    }

    [Fact]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-CNS-06")]
    public async Task An_approval_is_kept_when_more_scopes_are_recorded_later()
    {
        var (browser, _) = await NewConsentUserAsync();
        var payroll = await RegisterScopeAsync(consentRequired: true);
        var (clientId, _) = await CreateAppWithScopesAsync(firstParty: true, payroll);
        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", payroll])));
        var decided = await DecideAsync(browser, html, returnUrl, "allow", payroll);
        AssertCode(await browser.GetAsync(decided.Headers.Location!.OriginalString));

        AssertCode(await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", "profile"]))); // records profile silently
        AssertCode(await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", "profile", payroll])));
    }

    [Fact]
    [Trait("FR", "FR-CNS-002")]
    [Trait("AS", "AS-CNS-06")]
    public async Task An_approval_given_on_the_screen_before_the_flag_was_set_still_counts()
    {
        var (browser, _) = await NewConsentUserAsync();
        var payroll = await RegisterScopeAsync(consentRequired: false);
        var (clientId, _) = await CreateAppWithScopesAsync(firstParty: false, payroll);
        var (html, returnUrl, _) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", payroll])));
        var decided = await DecideAsync(browser, html, returnUrl, "allow", "openid", payroll);
        AssertCode(await browser.GetAsync(decided.Headers.Location!.OriginalString));

        await RequireConsentAsync(payroll);

        AssertCode(await browser.GetAsync(Url(clientId, Pkce().Challenge, ["openid", payroll])));
    }
}
