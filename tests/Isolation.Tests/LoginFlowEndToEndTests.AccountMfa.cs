using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.MfaTotp.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary><c>/account/v1/mfa</c> (FR-MFA-001, FR-MFA-003, FR-MFA-004): a person manages their own authenticator through the Account Portal's token, on the real stack.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private async Task<(HttpStatusCode Status, string Body)> MfaCallAsync(string? token, HttpMethod method, string path, object? body = null)
    {
        var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://a.auth.localhost") };
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    [Trait("FR", "FR-MFA-003")]
    public async Task A_person_sets_up_an_authenticator_through_the_portal_and_gets_recovery_codes_once()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);

        var before = await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/mfa");
        Assert.Equal(HttpStatusCode.OK, before.Status);
        Assert.False(JsonDocument.Parse(before.Body).RootElement.GetProperty("totpEnabled").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await MfaCallAsync(null, HttpMethod.Get, "/account/v1/mfa")).Status);

        var begun = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/mfa/totp:begin");
        Assert.Equal(HttpStatusCode.OK, begun.Status);
        var start = JsonDocument.Parse(begun.Body).RootElement;
        Assert.StartsWith("otpauth://totp/", start.GetProperty("secretUri").GetString(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(start.GetProperty("secret").GetString()));

        var wrong = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/mfa/totp:activate", new { code = "000000" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.Status);
        Assert.Contains("mfa.code_invalid", wrong.Body, StringComparison.Ordinal);
        var statusBefore = JsonDocument.Parse((await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/mfa")).Body).RootElement;
        Assert.False(statusBefore.GetProperty("totpEnabled").GetBoolean());
        Assert.Equal(0, statusBefore.GetProperty("methods").GetArrayLength()); // nothing enrolled: no method listed (FR-MFA-008)

        var secret = await PendingSecretAsync(OrgA, userId);
        var confirmed = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/mfa/totp:activate", new { code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) });

        Assert.Equal(HttpStatusCode.OK, confirmed.Status);
        var codes = JsonDocument.Parse(confirmed.Body).RootElement.GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Equal(10, codes.Count);
        var after = JsonDocument.Parse((await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/mfa")).Body).RootElement;
        Assert.True(after.GetProperty("totpEnabled").GetBoolean());
        Assert.Equal(10, after.GetProperty("recoveryCodesRemaining").GetInt32());
        Assert.Equal(["totp:secondary", "recovery_code:recovery"], after.GetProperty("methods").EnumerateArray().Select(m => m.GetProperty("methodId").GetString() + ":" + m.GetProperty("role").GetString()));
        Assert.All(codes, c => Assert.DoesNotContain(c, "x" + JsonSerializer.Serialize(after), StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Conflict, (await MfaCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/mfa/totp:begin")).Status);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-06")]
    public async Task Changing_or_removing_an_authenticator_needs_a_session_that_passed_the_second_step()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username); // signed in before the authenticator existed: its session has no second step
        await EnrolTotpAsync(OrgA, userId);

        var regenerate = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/mfa/recovery-codes:regenerate");
        var remove = await MfaCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/mfa/totp", new { code = "123456" });

        Assert.Equal(HttpStatusCode.Forbidden, regenerate.Status);
        Assert.Contains("account.second_step_required", regenerate.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, remove.Status);
        Assert.True(await _host.Services.GetRequiredService<IMfaService>().HasActiveTotpAsync(OrgA, userId, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    public async Task One_person_cannot_start_or_confirm_an_authenticator_for_another()
    {
        var (_, username) = await AccountUserAsync();
        var (neighbourId, _) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);

        var begun = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/mfa/totp:begin");

        Assert.Equal(HttpStatusCode.OK, begun.Status);
        Assert.Null(await new PostgresTotpStore(pg.App).FindAsync(OrgA, neighbourId, default));
    }

    [Fact]
    [Trait("FR", "FR-MFA-001")]
    public async Task Confirming_without_activating_turns_the_authenticator_on_and_makes_no_recovery_codes()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        Assert.Equal(HttpStatusCode.OK, (await MfaCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/mfa/totp:begin")).Status);
        var secret = await PendingSecretAsync(OrgA, userId);

        var confirmed = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/mfa/totp:confirm", new { code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) });

        Assert.Equal(HttpStatusCode.NoContent, confirmed.Status);
        var status = JsonDocument.Parse((await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/mfa")).Body).RootElement;
        Assert.True(status.GetProperty("totpEnabled").GetBoolean());
        Assert.Equal(0, status.GetProperty("recoveryCodesRemaining").GetInt32());
    }
}
