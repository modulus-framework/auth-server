using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.MfaTotp.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-MFA-004, AS-MFA-05: an organization that requires MFA makes a user without an authenticator enrol at login; one that does not, signs in with the password alone.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    [GeneratedRegex("<pre>([^<]+)</pre>")]
    private static partial Regex RecoveryBlock();

    private async Task<(Browser Browser, string Html, string ReturnUrl)> PasswordStepInBAsync(string clientId, string username)
    {
        var browser = new Browser(_host, "b");
        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
        var html = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var returnUrl = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value);
        var response = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(html).Groups[1].Value });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return (browser, await response.Content.ReadAsStringAsync(), returnUrl);
    }

    private static Task<HttpResponseMessage> SubmitEnrollmentAsync(Browser browser, string html, string returnUrl, string code) =>
        browser.PostAsync("/auth/login/enroll", new Dictionary<string, string> { ["code"] = code, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(html).Groups[1].Value });

    private async Task<byte[]> PendingSecretAsync(Guid org, Guid user)
    {
        var factor = (await new PostgresTotpStore(pg.App).FindAsync(org, user, default))!;
        var context = new byte[32];
        org.TryWriteBytes(context.AsSpan(0, 16));
        user.TryWriteBytes(context.AsSpan(16, 16));
        return new AesGcmSecretProtector(new MfaSecretKeyOptions(MfaKey)).Unprotect(factor.SecretCipher, context);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-05")]
    public async Task When_the_organization_requires_mfa_a_user_without_an_authenticator_enrols_before_any_session_exists()
    {
        var username = "req-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgB, username);
        var clientId = await CreateSpaAsync(OrgB);

        var (browser, html, returnUrl) = await PasswordStepInBAsync(clientId, username);

        Assert.Contains("Set up two-step verification", html, StringComparison.Ordinal);
        Assert.Contains("<code>", html, StringComparison.Ordinal);
        Assert.NotNull(browser.Cookie("__Host-synvro_mfa"));
        Assert.Null(browser.Cookie("__Host-synvro_session"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgB), ("u", userId)));

        // A wrong code leaves the user without a session and does not show the key again.
        var wrong = await SubmitEnrollmentAsync(browser, html, returnUrl, "000000");
        var wrongHtml = await wrong.Content.ReadAsStringAsync();
        Assert.Contains("The code is incorrect or has expired.", wrongHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<code>", wrongHtml, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro_session"));

        var secret = await PendingSecretAsync(OrgB, userId);
        var right = await SubmitEnrollmentAsync(browser, wrongHtml, returnUrl, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)));
        var rightHtml = await right.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, right.StatusCode);
        Assert.Contains("Recovery codes", rightHtml, StringComparison.Ordinal);
        Assert.Equal(10, RecoveryBlock().Match(rightHtml).Groups[1].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.NotNull(browser.Cookie("__Host-synvro_session"));
        Assert.Null(browser.Cookie("__Host-synvro_mfa"));
        Assert.Equal("pwd,otp,mfa", await ScalarAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgB), ("u", userId)));
        Assert.True(await _host.Services.GetRequiredService<IMfaService>().HasActiveTotpAsync(OrgB, userId, default));

        // The session works at the authorize endpoint.
        var back = await browser.GetAsync(returnUrl);
        Assert.StartsWith(Redirect, back.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public async Task An_enrolment_challenge_is_used_once_and_the_enrol_page_refuses_it_without_the_cookie()
    {
        var username = "once-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgB, username);
        var clientId = await CreateSpaAsync(OrgB);
        var (browser, html, returnUrl) = await PasswordStepInBAsync(clientId, username);
        var secret = await PendingSecretAsync(OrgB, userId);
        var code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));
        var cookie = browser.Cookie("__Host-synvro_mfa");
        Assert.Equal(System.Net.HttpStatusCode.OK, (await SubmitEnrollmentAsync(browser, html, returnUrl, code)).StatusCode);

        // Replaying the same challenge cookie in a fresh browser: no session.
        var replay = new Browser(_host, "b");
        replay.SetCookie("__Host-synvro_mfa", cookie!);
        var page = await (await replay.GetAsync("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl))).Content.ReadAsStringAsync();
        var response = await SubmitEnrollmentAsync(replay, page, returnUrl, code);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/auth/login", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Null(replay.Cookie("__Host-synvro_session"));
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public async Task A_challenge_of_an_enrolled_user_cannot_be_used_to_enrol_another_authenticator()
    {
        var username = "has-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgB, username);
        await EnrolTotpAsync(OrgB, userId);
        var clientId = await CreateSpaAsync(OrgB);
        var browser = new Browser(_host, "b");
        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
        var html = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var returnUrl = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value);
        var step = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(html).Groups[1].Value });
        var mfaHtml = await step.Content.ReadAsStringAsync();
        Assert.Contains("Verify your sign-in", mfaHtml, StringComparison.Ordinal);

        var response = await SubmitEnrollmentAsync(browser, mfaHtml, returnUrl, "123456");

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.Null(browser.Cookie("__Host-synvro_session"));
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public async Task When_the_organization_does_not_require_mfa_a_user_without_an_authenticator_signs_in_with_the_password_alone()
    {
        var username = "opt-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);

        var (_, browser) = await SignInAsync(clientId, username, Pkce().Challenge);

        Assert.NotNull(browser.Cookie("__Host-synvro_session"));
        Assert.Equal("pwd", await ScalarAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u", ("o", OrgA), ("u", userId)));
    }
}

public sealed partial class LoginFlowEndToEndTests
{
    private async Task RequireMfaForAsync(Guid org, Guid applicationId, bool required = true)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), "x", new Uri("https://x.auth.localhost/")));
        var result = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new SetApplicationMfaPolicyCommand(applicationId, required));
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-05")]
    public async Task An_application_that_requires_mfa_sends_a_password_only_session_back_to_the_login_where_the_user_enrols()
    {
        var username = "app-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SeedUserAsync(OrgA, username);
        var (plain, _) = await CreateWebAppAsync(OrgA, null);
        var (strict, strictId) = await CreateWebAppAsync(OrgA, null);
        await RequireMfaForAsync(OrgA, strictId);
        var (_, browser) = await SignInAsync(plain, username, Pkce().Challenge); // organization does not require MFA: password alone
        Assert.Equal("pwd", await ScalarAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL", ("o", OrgA), ("u", userId)));

        // Silent authentication for the strict application is refused; interactively the user goes to the login.
        var oldSession = browser.Cookie("__Host-synvro_session");
        var silent = await browser.GetAsync(AuthorizeUrl(strict, Pkce().Challenge) + "&prompt=none");
        Assert.Equal("login_required", Param(silent.Headers.Location!, "error"));
        var authorize = await browser.GetAsync(AuthorizeUrl(strict, Pkce().Challenge));
        Assert.StartsWith("/auth/login", authorize.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var html = await (await browser.GetAsync(authorize.Headers.Location.OriginalString)).Content.ReadAsStringAsync();
        var returnUrl = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value);

        var login = await browser.PostAsync("/auth/login", new Dictionary<string, string> { ["username"] = username, ["password"] = Password, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(html).Groups[1].Value });
        var enrolHtml = await login.Content.ReadAsStringAsync();

        Assert.Contains("Set up two-step verification", enrolHtml, StringComparison.Ordinal);
        Assert.Equal(oldSession, browser.Cookie("__Host-synvro_session")); // still the password-only session: nothing new until the enrolment succeeds
        var secret = await PendingSecretAsync(OrgA, userId);
        var done = await SubmitEnrollmentAsync(browser, enrolHtml, returnUrl, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)));
        Assert.Equal(System.Net.HttpStatusCode.OK, done.StatusCode);
        var back = await browser.GetAsync(returnUrl);
        Assert.StartsWith(Redirect, back.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.NotEqual(oldSession, browser.Cookie("__Host-synvro_session"));
        Assert.Contains("mfa", await ScalarAsync("SELECT array_to_string(amr, ',') FROM sessions.sessions WHERE organization_id = @o AND user_id = @u AND revoked_at IS NULL", ("o", OrgA), ("u", userId)), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    public async Task Turning_the_application_requirement_off_lets_a_password_only_session_through_again()
    {
        var username = "off-" + Guid.NewGuid().ToString("N")[..8];
        await SeedUserAsync(OrgA, username);
        var (client, id) = await CreateWebAppAsync(OrgA, null);
        var (_, browser) = await SignInAsync(client, username, Pkce().Challenge);
        await RequireMfaForAsync(OrgA, id);
        Assert.StartsWith("/auth/login", (await browser.GetAsync(AuthorizeUrl(client, Pkce().Challenge))).Headers.Location!.OriginalString, StringComparison.Ordinal);

        await RequireMfaForAsync(OrgA, id, required: false);

        Assert.StartsWith(Redirect, (await browser.GetAsync(AuthorizeUrl(client, Pkce().Challenge))).Headers.Location!.ToString(), StringComparison.Ordinal);
    }
}

/// <summary>The settings reader behind the enforcement: it reads the organization's own setting as the platform role and fails closed.</summary>
[Collection("postgres")]
public sealed class OrganizationAuthPolicyTests(PostgresFixture pg)
{
    private async Task<Guid> SeedAsync(string settings)
    {
        var id = Guid.CreateVersion7();
        var slug = "pol-" + id.ToString("N")[^12..];
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            "INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, settings_jsonb) VALUES (@id, @slug, 'Policy', 'Active', @host, 'https://' || @host || '/', @settings::jsonb)",
            connection);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", slug);
        cmd.Parameters.AddWithValue("host", slug + ".auth.localhost");
        cmd.Parameters.AddWithValue("settings", settings);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    [Theory]
    [InlineData("{\"mfa\":{\"required\":true}}", true)]
    [InlineData("{\"mfa\":{\"required\":false}}", false)]
    [InlineData("{}", false)]
    [Trait("FR", "FR-MFA-004")]
    public async Task The_policy_reads_the_organizations_own_setting(string settings, bool expected)
    {
        var policy = new Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution.PostgresOrganizationAuthPolicy(pg.App);

        Assert.Equal(expected, await policy.IsMfaRequiredAsync(await SeedAsync(settings), default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("Category", "Isolation")]
    public async Task An_unknown_organization_or_a_non_boolean_setting_is_an_error_never_not_required()
    {
        var policy = new Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution.PostgresOrganizationAuthPolicy(pg.App);

        await Assert.ThrowsAsync<InvalidOperationException>(() => policy.IsMfaRequiredAsync(Guid.CreateVersion7(), default));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await policy.IsMfaRequiredAsync(await SeedAsync("{\"mfa\":{\"required\":\"yes\"}}"), default));
    }
}
