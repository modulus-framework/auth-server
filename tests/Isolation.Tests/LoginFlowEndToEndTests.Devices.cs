using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>The device routes of the admin and account APIs (FR-SES-010), on the real stack.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    /// <summary>Enrols a device as the sign-in step of module 009 will: by the module's contract, for a person already authenticated.</summary>
    private async Task<Guid> EnrolDeviceAsync(Guid user)
    {
        const string issuer = "https://a.auth.localhost/";
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        static string Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var point = key.ExportParameters(false).Q;
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri(issuer)));
        var devices = scope.ServiceProvider.GetRequiredService<IDeviceEnrollment>();
        var challenge = await devices.ChallengeAsync(OrgA, user, DeviceProofPurpose.Enroll, default);
        var signature = key.SignData(System.Text.Encoding.UTF8.GetBytes($"synvro-device-proof-v1\nenroll\n{issuer}\n{user}\n{challenge.Id}\n{challenge.Nonce}"), System.Security.Cryptography.HashAlgorithmName.SHA256);
        var result = await devices.RequestAsync(
            OrgA, user, issuer, new(new("EC", "P-256", Url(point.X!), Url(point.Y!)), new(challenge.Id, challenge.Nonce, Url(signature)), "Laptop"), default);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        return result.Value;
    }

    private static string DevicesUrl(Guid org, Guid user, string tail = "") => $"/admin/v1/organizations/{org}/users/{user}/devices{tail}";

    [Fact]
    [Trait("FR", "FR-SES-010")]
    [Trait("AS", "AS-SES-15")]
    public async Task An_administrator_decides_on_a_device_and_the_person_sees_and_removes_it()
    {
        var (userId, username) = await AccountUserAsync();
        var (neighbourId, neighbourName) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var neighbour = await SignInThroughPortalAsync(neighbourName);
        var id = await EnrolDeviceAsync(userId);

        var listed = await AdminCallAsync(HttpMethod.Get, DevicesUrl(OrgA, userId));
        Assert.True(listed.Status == HttpStatusCode.OK, listed.Status + " " + listed.Body);
        var device = Assert.Single(Items(listed.Body));
        Assert.Equal((id, "Pending"), (device.GetProperty("id").GetGuid(), device.GetProperty("state").GetString()));
        Assert.DoesNotContain("publicKey", listed.Body, StringComparison.Ordinal);

        _access.SteppedUp = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, userId, $"/{id}:approve"))).Status);
        _access.SteppedUp = true;
        _access.Denied.Add("device.approve");
        Assert.Equal(HttpStatusCode.Forbidden, (await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, userId, $"/{id}:approve"))).Status);
        _access.Denied.Remove("device.approve");
        Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, userId, $"/{id}:approve"), "b")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, neighbourId, $"/{id}:approve"))).Status);

        foreach (var (verb, state) in new[] { ("approve", "Approved"), ("suspend", "Suspended"), ("reinstate", "Approved") })
        {
            var done = await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, userId, $"/{id}:{verb}"));
            Assert.True(done.Status == HttpStatusCode.OK, verb + " " + done.Status + " " + done.Body);
            Assert.Equal(state, JsonDocument.Parse(done.Body).RootElement.GetProperty("state").GetString());
        }

        // The refused attempts are recorded too, so only successes are counted.
        Assert.Equal("3", await ScalarAsync(
            "SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action IN ('device.approve', 'device.suspend', 'device.reinstate') AND target_id = @t AND outcome = 'success'", ("o", OrgA), ("t", id.ToString())));

        Assert.Equal(HttpStatusCode.Conflict, (await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, userId, $"/{id}:reject"))).Status);

        Assert.Single(Items((await SessionsCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/devices")).Body));
        Assert.Empty(Items((await SessionsCallAsync(neighbour.AccessToken, HttpMethod.Get, "/account/v1/devices")).Body));
        Assert.Equal(HttpStatusCode.NotFound, (await SessionsCallAsync(neighbour.AccessToken, HttpMethod.Delete, $"/account/v1/devices/{id}")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(null, HttpMethod.Get, "/account/v1/devices")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SessionsCallAsync(mine.AccessToken, HttpMethod.Delete, $"/account/v1/devices/{id}")).Status);
        Assert.Equal("Revoked", await ScalarAsync("SELECT state FROM sessions.device_registrations WHERE id = @u", ("u", id)));
    }

    [Fact]
    [Trait("FR", "FR-SES-011")]
    [Trait("AS", "AS-SES-16")]
    public async Task The_readiness_report_lists_active_people_with_no_approved_device_to_those_who_may_read_devices()
    {
        var (ready, _) = await AccountUserAsync();
        var (waiting, waitingName) = await AccountUserAsync();
        var (bare, _) = await AccountUserAsync();
        var readyDevice = await EnrolDeviceAsync(ready);
        Assert.Equal(HttpStatusCode.OK, (await AdminCallAsync(HttpMethod.Post, DevicesUrl(OrgA, ready, $"/{readyDevice}:approve"))).Status);
        await EnrolDeviceAsync(waiting);
        var url = $"/admin/v1/organizations/{OrgA}/reports/device-readiness";

        var answer = await AdminCallAsync(HttpMethod.Get, url);

        Assert.True(answer.Status == HttpStatusCode.OK, answer.Status + " " + answer.Body);
        var report = JsonDocument.Parse(answer.Body).RootElement;
        var users = report.GetProperty("users").EnumerateArray().ToDictionary(u => u.GetProperty("userId").GetGuid());
        Assert.False(users.ContainsKey(ready), "a person with an approved device is ready");
        Assert.Equal((waitingName, true), (users[waiting].GetProperty("username").GetString(), users[waiting].GetProperty("pendingRequest").GetBoolean()));
        Assert.False(users[bare].GetProperty("pendingRequest").GetBoolean());
        Assert.Equal(users.Count, report.GetProperty("total").GetInt32());
        Assert.True(report.TryGetProperty("generatedAt", out _));

        _access.Denied.Add("device.read");
        Assert.Equal(HttpStatusCode.Forbidden, (await AdminCallAsync(HttpMethod.Get, url)).Status);
        _access.Denied.Remove("device.read");
        Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(HttpMethod.Get, url, "b")).Status);
    }
}
