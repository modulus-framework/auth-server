using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.TestHost;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Device lock at sign-in and at every later use of a session (FR-SES-006, FR-SES-007, FR-SES-008, FR-SES-011): the real pages, token endpoint and PostgreSQL. The browser's key is a P-256
/// key here; what the page's script does with it is in <see cref="DeviceKey"/>.
/// </summary>
public sealed partial class LoginFlowEndToEndTests
{
    private sealed class DeviceKey : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        private static string Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        /// <summary>The fields the script fills in before it sends the form.</summary>
        public Dictionary<string, string> Answer(string page, string step)
        {
            var point = _key.ExportParameters(false).Q;
            string Value(string pattern) => WebUtility.HtmlDecode(Regex.Match(page, pattern).Groups[1].Value);
            var message = Value(step == "enroll" ? "data-enroll=\"([^\"]*)\"" : "data-signin=\"([^\"]*)\"");
            Dictionary<string, string> form = new()
            {
                ["step"] = step, ["x"] = Url(point.X!), ["y"] = Url(point.Y!), ["label"] = "Laptop",
                ["signature"] = Url(_key.SignData(Encoding.UTF8.GetBytes(message), HashAlgorithmName.SHA256)),
            };
            foreach (var name in new[] { "csrf", "return_url", "signin_nonce", "enroll_id", "enroll_nonce" })
            {
                form[name] = Value($"name=\"{name}\" value=\"([^\"]*)\"");
            }

            return form;
        }

        public void Dispose() => _key.Dispose();
    }

    private async Task<(HttpStatusCode Status, string Body, string? ETag)> DevicePolicyAsync(HttpMethod method, object? body = null, string? version = null)
    {
        using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://a.auth.localhost") };
        using var request = new HttpRequestMessage(method, $"/admin/v1/organizations/{OrgA}/device-policy");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await AdminTokenAsync("a"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (version is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", version);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.ETag?.Tag);
    }

    private static object Policy(string mode, string? reason = null) => new { mode, approvalMode = "admin", maxDevicesPerUser = 3, reason };

    private async Task SetDeviceModeAsync(string mode)
    {
        var read = await DevicePolicyAsync(HttpMethod.Get);
        var saved = await DevicePolicyAsync(HttpMethod.Put, Policy(mode, "test"), read.ETag);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Status + " " + saved.Body);
    }

    /// <summary>Signs in with the password and stops where the flow goes next.</summary>
    private async Task<(Browser Browser, HttpResponseMessage Answer, string ReturnUrl, string Client, string Verifier)> PasswordStepAsync(string username, string client, Browser? browser = null)
    {
        var (verifier, challenge) = Pkce();
        browser ??= new Browser(_host);
        var first = await browser.GetAsync(AuthorizeUrl(client, challenge).Replace("scope=openid%20profile", "scope=openid%20offline_access", StringComparison.Ordinal));
        var page = await (await browser.GetAsync(first.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        var returnUrl = WebUtility.HtmlDecode(ReturnField().Match(page).Groups[1].Value);
        var answer = await browser.PostAsync("/auth/login", new() { ["username"] = username, ["password"] = Password, ["return_url"] = returnUrl, ["csrf"] = CsrfField().Match(page).Groups[1].Value });
        return (browser, answer, returnUrl, client, verifier);
    }

    private static async Task<string> DevicePageAsync(Browser browser, HttpResponseMessage answer)
    {
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.StartsWith("/auth/device?", answer.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro-session"));
        var shown = await browser.GetAsync(answer.Headers.Location!.OriginalString);
        var policy = string.Join(";", shown.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("script-src 'nonce-", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe", policy, StringComparison.Ordinal);
        return await shown.Content.ReadAsStringAsync();
    }

    private static async Task<string> RefreshTokenAsync(Browser browser, string returnUrl, string client, string verifier)
    {
        var back = await browser.GetAsync(returnUrl);
        var code = Param(back.Headers.Location!, "code");
        Assert.True(code.Length > 0, back.Headers.Location!.ToString());
        var token = await browser.TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = client, ["redirect_uri"] = Redirect });
        var body = await token.Content.ReadAsStringAsync();
        Assert.True(token.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("refresh_token").GetString()!;
    }

    private async Task<(HttpStatusCode Status, string Token)> RefreshAsync(string token, string client)
    {
        var response = await new Browser(_host).TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = token, ["client_id"] = client });
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, response.IsSuccessStatusCode ? JsonDocument.Parse(body).RootElement.GetProperty("refresh_token").GetString()! : body);
    }

    private Task<string> DenialsAsync(Guid user, string outcome) =>
        ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'device.access_denied' AND target_id = @t AND outcome = @r", ("o", OrgA), ("t", user.ToString()), ("r", outcome));

    private async Task<Guid> ApprovedDeviceAsync(Guid user, string username, string client, DeviceKey key)
    {
        var (browser, answer, _, _, _) = await PasswordStepAsync(username, client);
        var page = await DevicePageAsync(browser, answer);
        await browser.PostAsync("/auth/device", key.Answer(page, "enroll"));
        var id = Guid.Parse(await ScalarAsync("SELECT id::text FROM sessions.device_registrations WHERE user_id = @u AND state = 'Pending'", ("u", user)));
        var approved = await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, user, $"/{id}:approve"));
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Status + " " + approved.Body);
        return id;
    }

    [Fact]
    [Trait("FR", "FR-SES-006")]
    [Trait("AS", "AS-SES-08")]
    public async Task Device_lock_is_off_until_set_and_enforcing_needs_step_up_a_reason_and_an_approved_device_of_the_asker()
    {
        var read = await DevicePolicyAsync(HttpMethod.Get);
        Assert.Equal((HttpStatusCode.OK, "\"0\""), (read.Status, read.ETag));
        Assert.Equal("off", JsonDocument.Parse(read.Body).RootElement.GetProperty("mode").GetString());

        _access.SteppedUp = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await DevicePolicyAsync(HttpMethod.Put, Policy("monitor"), read.ETag)).Status);
        _access.SteppedUp = true;
        _access.Denied.Add("device.policy.manage");
        Assert.Equal(HttpStatusCode.Forbidden, (await DevicePolicyAsync(HttpMethod.Put, Policy("monitor"), read.ETag)).Status);
        _access.Denied.Remove("device.policy.manage");

        Assert.Contains("device.reason_required", (await DevicePolicyAsync(HttpMethod.Put, Policy("enforce"), read.ETag)).Body, StringComparison.Ordinal);
        // The asker here is a machine client: it has no device, so it cannot be the one who turns enforcement on.
        Assert.Contains("device.self_lockout", (await DevicePolicyAsync(HttpMethod.Put, Policy("enforce", "lock down"), read.ETag)).Body, StringComparison.Ordinal);
        Assert.Contains("device.approval_mode_unavailable", (await DevicePolicyAsync(HttpMethod.Put, new { mode = "monitor", approvalMode = "anybody", maxDevicesPerUser = 3 }, read.ETag)).Body, StringComparison.Ordinal);

        var saved = await DevicePolicyAsync(HttpMethod.Put, Policy("monitor"), read.ETag);
        Assert.Equal((HttpStatusCode.OK, "\"1\""), (saved.Status, saved.ETag));
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await DevicePolicyAsync(HttpMethod.Put, Policy("off"), read.ETag)).Status);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'device.policy_update' AND outcome = 'success'", ("o", OrgA)));
    }

    [Fact]
    [Trait("FR", "FR-SES-011")]
    [Trait("AS", "AS-SES-16")]
    public async Task In_monitor_mode_an_unknown_device_is_let_in_after_the_device_page_and_the_would_be_refusal_is_recorded()
    {
        var (userId, username) = await AccountUserAsync();
        var client = await CreateSpaAsync(OrgA, "offline_access");
        await SetDeviceModeAsync("monitor");
        using var key = new DeviceKey();

        var (browser, answer, returnUrl, _, verifier) = await PasswordStepAsync(username, client);
        var page = await DevicePageAsync(browser, answer);
        var offered = await browser.PostAsync("/auth/device", key.Answer(page, "prove"));
        var register = await offered.Content.ReadAsStringAsync();
        Assert.Contains("data-offer=\"new\"", register, StringComparison.Ordinal);
        Assert.Contains("value=\"continue\"", register, StringComparison.Ordinal);

        var form = key.Answer(register, "continue");
        var done = await browser.PostAsync("/auth/device", form);

        Assert.Equal(returnUrl, done.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(await RefreshTokenAsync(browser, returnUrl, client, verifier), client)).Status);
        Assert.Equal("1", await DenialsAsync(userId, "success"));
        Assert.Equal("0", await DenialsAsync(userId, "denied"));
    }

    [Fact]
    [Trait("FR", "FR-SES-007")]
    [Trait("FR", "FR-SES-008")]
    [Trait("AS", "AS-SES-09")]
    [Trait("AS", "AS-SES-10")]
    [Trait("AS", "AS-SES-12")]
    public async Task Under_enforce_only_an_approved_device_gets_a_session_and_losing_the_approval_ends_it_and_its_tokens()
    {
        var (adminId, adminName) = await AccountUserAsync();
        var (userId, username) = await AccountUserAsync();
        var client = await CreateSpaAsync(OrgA, "offline_access");

        // A session and a refresh token from before device lock.
        var (earlier, signedIn, earlierReturn, _, earlierVerifier) = await PasswordStepAsync(username, client);
        Assert.Equal(earlierReturn, signedIn.Headers.Location!.OriginalString);
        var unbound = await RefreshTokenAsync(earlier, earlierReturn, client, earlierVerifier);

        await SetDeviceModeAsync("monitor");
        using var key = new DeviceKey();
        var device = await ApprovedDeviceAsync(userId, username, client, key);
        // Enforcement is switched on directly: the guard that wants the asker's own device is tested apart, and the asker of these tests is a machine client.
        await ExecAsync("UPDATE sessions.device_policies SET mode = 'enforce' WHERE organization_id = @o", ("o", OrgA));

        // What was not bound to a device stops at once.
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(unbound, client)).Status);
        var silent = await earlier.GetAsync(AuthorizeUrl(client, Pkce().Challenge) + "&prompt=none");
        Assert.Equal("login_required", Param(silent.Headers.Location!, "error"));

        // The right password from a browser with another key: no session, and the refusal is recorded.
        using var thief = new DeviceKey();
        var (other, answered, _, _, _) = await PasswordStepAsync(username, client);
        var page = await DevicePageAsync(other, answered);
        Assert.DoesNotContain("value=\"continue\"", page, StringComparison.Ordinal);
        var skipped = await other.PostAsync("/auth/device", thief.Answer(page, "continue"));
        Assert.Null(other.Cookie("__Host-synvro-session"));
        var refused = await other.PostAsync("/auth/device", thief.Answer(await skipped.Content.ReadAsStringAsync(), "prove"));
        Assert.Contains("data-offer=\"new\"", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(other.Cookie("__Host-synvro-session"));
        Assert.Equal("1", await DenialsAsync(userId, "denied"));

        // A replayed answer, and another person's device key, are no proof.
        var (mine, again, returnUrl, _, verifier) = await PasswordStepAsync(username, client);
        var fresh = await DevicePageAsync(mine, again);
        var proof = key.Answer(fresh, "prove");
        var forged = new Dictionary<string, string>(proof) { ["signature"] = thief.Answer(fresh, "prove")["signature"] };
        var wrong = await mine.PostAsync("/auth/device", forged);
        Assert.Null(mine.Cookie("__Host-synvro-session"));
        var retry = await wrong.Content.ReadAsStringAsync();
        var replayed = await mine.PostAsync("/auth/device", new Dictionary<string, string>(proof) { ["csrf"] = CsrfField().Match(retry).Groups[1].Value });
        Assert.Null(mine.Cookie("__Host-synvro-session"));

        var done = await mine.PostAsync("/auth/device", key.Answer(await replayed.Content.ReadAsStringAsync(), "prove"));
        Assert.Equal(returnUrl, done.Headers.Location!.OriginalString);
        var bound = await RefreshTokenAsync(mine, returnUrl, client, verifier);
        var (status, next) = await RefreshAsync(bound, client);
        Assert.True(status == HttpStatusCode.OK, next);

        var suspended = await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, userId, $"/{device}:suspend"));
        Assert.Equal(HttpStatusCode.OK, suspended.Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(next, client)).Status);

        var (locked, last, _, _, _) = await PasswordStepAsync(username, client);
        var denied = await locked.PostAsync("/auth/device", key.Answer(await DevicePageAsync(locked, last), "prove"));
        Assert.Contains("device_not_authorized", await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(locked.Cookie("__Host-synvro-session"));
        _ = (adminId, adminName);
    }

    [Fact]
    [Trait("FR", "FR-SES-007")]
    [Trait("AS", "AS-SES-10")]
    public async Task A_wrong_password_says_the_same_and_never_reaches_the_device_page_and_the_page_needs_a_pending_sign_in()
    {
        var (_, username) = await AccountUserAsync();
        var client = await CreateSpaAsync(OrgA, "offline_access");
        await SetDeviceModeAsync("monitor");

        var browser = new Browser(_host);
        var direct = await browser.GetAsync("/auth/device?return_url=%2Fconnect%2Fauthorize");
        Assert.StartsWith("/auth/login?", direct.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.GetAsync("/auth/device?return_url=https%3A%2F%2Felsewhere.example")).StatusCode);

        var page = await (await browser.GetAsync("/auth/login?return_url=%2Fconnect%2Fauthorize")).Content.ReadAsStringAsync();
        var wrong = await browser.PostAsync("/auth/login", new() { ["username"] = username, ["password"] = "not the password at all", ["return_url"] = "/connect/authorize", ["csrf"] = CsrfField().Match(page).Groups[1].Value });
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("The username or password is incorrect.", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro-device-step"));
        _ = client;
    }

    private static Dictionary<string, string> WithCode(Dictionary<string, string> form, string code) => new(form) { ["code"] = code };

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("FR", "FR-AUD-006")]
    [Trait("AS", "AS-API-04")]
    public async Task A_repeated_enrollment_code_request_issues_no_second_code_and_does_not_give_the_first_one_again()
    {
        var (userId, _) = await AccountUserAsync();
        var path = $"/admin/v1/organizations/{OrgA}/users/{userId}/device-enrollment-codes";
        var key = Guid.NewGuid().ToString();

        var first = await AdminCallAsync(HttpMethod.Post, path, idempotencyKey: key);
        var second = await AdminCallAsync(HttpMethod.Post, path, idempotencyKey: key);

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal(HttpStatusCode.Created, second.Status);
        var code = JsonDocument.Parse(first.Body).RootElement.GetProperty("code").GetString()!;
        Assert.Equal(string.Empty, JsonDocument.Parse(second.Body).RootElement.GetProperty("code").GetString());
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM sessions.device_enrollment_codes WHERE user_id = @u", ("u", userId)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.idempotency_keys WHERE response::text LIKE '%' || @c || '%'", ("c", code)));
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-14")]
    public async Task Under_enforce_an_administrators_code_registers_a_lost_device_once_and_a_wrong_or_used_code_lets_nothing_in()
    {
        var (userId, username) = await AccountUserAsync();
        var client = await CreateSpaAsync(OrgA, "offline_access");
        await SetDeviceModeAsync("monitor");
        await ExecAsync("UPDATE sessions.device_policies SET mode = 'enforce' WHERE organization_id = @o", ("o", OrgA));

        var issued = await AdminCallAsync(HttpMethod.Post, $"/admin/v1/organizations/{OrgA}/users/{userId}/device-enrollment-codes");
        Assert.True(issued.Status == HttpStatusCode.Created, issued.Status + " " + issued.Body);
        var code = JsonDocument.Parse(issued.Body).RootElement.GetProperty("code").GetString()!;
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM sessions.device_enrollment_codes WHERE user_id = @u AND used_at IS NULL", ("u", userId)));

        var (browser, answer, returnUrl, _, verifier) = await PasswordStepAsync(username, client);
        using var key = new DeviceKey();
        var page = await DevicePageAsync(browser, answer);
        Assert.Null(browser.Cookie("__Host-synvro-session"));

        var wrong = await browser.PostAsync("/auth/device", WithCode(key.Answer(page, "enroll"), "ZZZZZ-ZZZZZ"));
        var retry = await wrong.Content.ReadAsStringAsync();
        Assert.Contains("wrong, already used or expired", retry, StringComparison.Ordinal);
        Assert.Null(browser.Cookie("__Host-synvro-session"));

        var done = await browser.PostAsync("/auth/device", WithCode(key.Answer(retry, "enroll"), code));
        Assert.Equal(returnUrl, done.Headers.Location!.OriginalString);
        var bound = await RefreshTokenAsync(browser, returnUrl, client, verifier);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(bound, client)).Status);
        Assert.Equal("Approved", await ScalarAsync("SELECT state FROM sessions.device_registrations WHERE user_id = @u", ("u", userId)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'device.enrollment_code_use'", ("o", OrgA)));

        // The same code on another browser, with another key: used, so nothing.
        using var thief = new DeviceKey();
        var (other, again, _, _, _) = await PasswordStepAsync(username, client);
        var otherPage = await DevicePageAsync(other, again);
        var reused = await other.PostAsync("/auth/device", WithCode(thief.Answer(otherPage, "enroll"), code));
        Assert.Contains("wrong, already used or expired", await reused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(other.Cookie("__Host-synvro-session"));
    }
}
