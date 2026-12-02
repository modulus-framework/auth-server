using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Consent.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary><c>/account/v1/consents</c> (FR-CNS-003, AS-CNS-04): a person lists the consents they gave and revokes one; the application's tokens for that person end, nobody else's.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private sealed record Org(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private async Task GrantAsync(Guid user, Guid application, params string[] scopes)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IConsentGrants>().GrantAsync(OrgA, user, application, scopes, null, default);
    }

    [Fact]
    [Trait("FR", "FR-CNS-003")]
    [Trait("AS", "AS-CNS-04")]
    public async Task A_person_lists_the_consents_they_gave_and_nobody_elses()
    {
        var (userId, username) = await AccountUserAsync();
        var (neighbourId, _) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var app = Guid.CreateVersion7();
        await GrantAsync(userId, app, "profile", "openid");
        await GrantAsync(neighbourId, Guid.CreateVersion7(), "email");

        var read = await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/consents");

        Assert.Equal(HttpStatusCode.OK, read.Status);
        var items = JsonDocument.Parse(read.Body).RootElement.GetProperty("items").EnumerateArray().ToList();
        var item = Assert.Single(items);
        Assert.Equal(app.ToString(), item.GetProperty("applicationId").GetString());
        Assert.Equal(["openid", "profile"], item.GetProperty("grantedScopes").EnumerateArray().Select(s => s.GetString()));
        Assert.False(string.IsNullOrEmpty(item.GetProperty("applicationName").GetString()));
        Assert.True(item.TryGetProperty("id", out _));
        Assert.Equal(HttpStatusCode.Unauthorized, (await MfaCallAsync(null, HttpMethod.Get, "/account/v1/consents")).Status);
    }

    [Fact]
    [Trait("FR", "FR-CNS-003")]
    [Trait("AS", "AS-CNS-04")]
    public async Task Revoking_a_consent_removes_it_and_ends_the_applications_tokens_for_that_person_only()
    {
        var (userId, username) = await AccountUserAsync();
        var (_, neighbourName) = await AccountUserAsync();
        var portal = await PortalAsync();
        var portalApplication = Guid.Parse(await ScalarAsync("SELECT id::text FROM protocol.oidc_applications WHERE client_id = @c", ("c", portal.ClientId)));
        var other = Guid.CreateVersion7();
        var mine = await SignInThroughPortalAsync(username);
        var neighbour = await SignInThroughPortalAsync(neighbourName);
        await GrantAsync(userId, other, "openid");
        await GrantAsync(userId, portalApplication, "openid", "account");

        // A consent for an application that has no tokens of the person ends without touching anything else.
        var first = await MfaCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/consents/" + other);
        Assert.Equal(HttpStatusCode.NoContent, first.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await MfaCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/consents/" + other)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await MfaCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/consents/not-an-id")).Status);
        Assert.Equal(HttpStatusCode.OK, (await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/consents")).Status);

        // The portal's own consent: its tokens for this person end, the neighbour's keep working.
        var revoked = await MfaCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/consents/" + portalApplication);
        Assert.Equal(HttpStatusCode.NoContent, revoked.Status);

        Assert.Equal(HttpStatusCode.Unauthorized, (await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/consents")).Status);
        Assert.Equal(HttpStatusCode.OK, (await MfaCallAsync(neighbour.AccessToken, HttpMethod.Get, "/account/v1/consents")).Status);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'consent.revoke' AND actor_id = @u AND target_id = @t", ("o", OrgA), ("u", userId), ("t", portalApplication.ToString())));
    }
}
