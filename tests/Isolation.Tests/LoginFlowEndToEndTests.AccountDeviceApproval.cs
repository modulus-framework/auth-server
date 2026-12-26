using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;

namespace Synvro.Isolation.Tests;

/// <summary><c>/account/v1/devices/challenges</c> and <c>/account/v1/devices/{id}:approve</c> (FR-SES-009): the Account Portal's routes for approval from an existing device, on the real stack.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private async Task<(HttpStatusCode Status, string Body)> DeviceApprovalCallAsync(string? token, HttpMethod method, string path, string? json = null)
    {
        var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://a.auth.localhost") };
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("FR", "FR-SES-009")]
    [Trait("AS", "AS-SES-13")]
    public async Task The_approval_routes_need_the_persons_own_token_and_refuse_an_unknown_device()
    {
        var (_, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var body = JsonSerializer.Serialize(new { deviceId = Guid.NewGuid(), approverDeviceId = Guid.NewGuid() });
        var approverBody = JsonSerializer.Serialize(new { approverDeviceId = Guid.NewGuid(), challengeId = Guid.NewGuid(), signature = "x" });

        Assert.Equal(HttpStatusCode.Unauthorized, (await DeviceApprovalCallAsync(null, HttpMethod.Post, "/account/v1/devices/challenges", body)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeviceApprovalCallAsync(null, HttpMethod.Post, $"/account/v1/devices/{Guid.NewGuid()}:approve", approverBody)).Status);

        // The organization approves by administrator unless it chose otherwise.
        var (status, refusal) = await DeviceApprovalCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/devices/challenges", body);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("device.approval_mode_forbidden", refusal, StringComparison.Ordinal);
    }
}
