using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;

namespace Synvro.Isolation.Tests;

/// <summary><c>/admin/v1/organizations/{id}/users/{userId}/sessions</c> (FR-SES-003): an administrator lists and ends a user's sessions, on the real stack.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private static string SessionsUrl(Guid org, Guid user, string tail = "") => $"/admin/v1/organizations/{org}/users/{user}/sessions{tail}";

    private readonly Dictionary<string, string> _adminTokens = [];

    /// <summary>
    /// A token for the admin API of that organization: a machine client with the <c>admin</c> scope, through the real token endpoint and bearer check. Permissions and step-up are the
    /// fake <c>Allow</c> of this host, so a refusal here comes from the command pipeline.
    /// </summary>
    private async Task<string> AdminTokenAsync(string organization)
    {
        if (_adminTokens.TryGetValue(organization, out var token))
        {
            return token;
        }

        var org = organization == "a" ? OrgA : OrgB;
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), organization, new Uri($"https://{organization}.auth.localhost/")));
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateApplicationCommand("Operations", "m2m", [], ["admin"], ["client_credentials"], true, null));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        var response = await new Browser(_host, organization).TokenAsync(new() { ["grant_type"] = "client_credentials", ["scope"] = "admin", ["client_id"] = created.Value.Application.ClientId, ["client_secret"] = created.Value.ClientSecret! });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return _adminTokens[organization] = JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task<(HttpStatusCode Status, string Body)> AdminCallAsync(HttpMethod method, string path, string organization = "a", string? idempotencyKey = null)
    {
        using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await AdminTokenAsync(organization));
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private Task<string> SessionIdsAsync(Guid user) => ScalarAsync("SELECT coalesce(string_agg(id::text, ',' ORDER BY id DESC), '') FROM sessions.sessions WHERE user_id = @u AND revoked_at IS NULL", ("u", user));

    private Task<string> AdminRecordsAsync(string action, Guid target, string outcome = "success") =>
        ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = @a AND target_id = @t AND outcome = @r AND actor_type = 'user'", ("o", OrgA), ("a", action), ("t", target.ToString()), ("r", outcome));

    [Fact]
    [Trait("FR", "FR-SES-003")]
    [Trait("AS", "AS-SES-21")]
    public async Task An_administrator_lists_a_users_live_sessions_in_pages_without_any_secret()
    {
        var (userId, username) = await AccountUserAsync();
        var (neighbourId, neighbourName) = await AccountUserAsync();
        await SignInThroughPortalAsync(username);
        await SignInThroughPortalAsync(username);
        await SignInThroughPortalAsync(username);
        await SignInThroughPortalAsync(neighbourName);
        var ids = (await SessionIdsAsync(userId)).Split(',');

        var first = await AdminCallAsync(HttpMethod.Get, SessionsUrl(OrgA, userId) + "?limit=2");

        Assert.True(first.Status == HttpStatusCode.OK, first.Status + " " + first.Body);
        var cursor = JsonDocument.Parse(first.Body).RootElement.GetProperty("nextCursor").GetString();
        var second = await AdminCallAsync(HttpMethod.Get, SessionsUrl(OrgA, userId) + "?limit=2&cursor=" + cursor);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(second.Body).RootElement.GetProperty("nextCursor").ValueKind);
        var all = Items(first.Body).Concat(Items(second.Body)).ToList();
        Assert.Equal(ids, all.Select(i => i.GetProperty("id").GetString()));
        Assert.All(all, i => Assert.Equal(["absoluteExpiresAt", "createdAt", "current", "id", "idleExpiresAt", "lastSeenAt", "status", "unusual"], i.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        Assert.All(all, i => Assert.False(i.GetProperty("current").GetBoolean()));

        // An ended session is not listed.
        await AdminCallAsync(HttpMethod.Delete, SessionsUrl(OrgA, userId, "/" + ids[0]));
        Assert.Equal(ids[1..], Items((await AdminCallAsync(HttpMethod.Get, SessionsUrl(OrgA, userId))).Body).Select(i => i.GetProperty("id").GetString()));

        var badCursor = await AdminCallAsync(HttpMethod.Get, SessionsUrl(OrgA, userId) + "?cursor=%21%21");
        Assert.True(badCursor.Status == HttpStatusCode.UnprocessableEntity && badCursor.Body.Contains("request.invalid_cursor", StringComparison.Ordinal), badCursor.Status + " " + badCursor.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(HttpMethod.Get, SessionsUrl(OrgA, Guid.CreateVersion7()))).Status);

        _access.Denied.Add("session.read");
        Assert.Equal(HttpStatusCode.Forbidden, (await AdminCallAsync(HttpMethod.Get, SessionsUrl(OrgA, userId))).Status);
        _ = neighbourId;
    }

    [Fact]
    [Trait("FR", "FR-SES-003")]
    [Trait("AS", "AS-SES-22")]
    public async Task An_administrator_ends_one_session_and_its_tokens_but_no_other()
    {
        var (userId, username) = await AccountUserAsync();
        var kept = await SignInThroughPortalAsync(username);
        var ended = await SignInThroughPortalAsync(username);
        var target = Guid.Parse(Items((await SessionsCallAsync(ended.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Body).Single(i => i.GetProperty("current").GetBoolean()).GetProperty("id").GetString()!);
        var url = SessionsUrl(OrgA, userId, "/" + target);
        // A refresh token outlives the access token: only revoking the session's token families ends it.
        var spa = await CreateSpaAsync(OrgA, "offline_access");
        var offline = await OfflineRefreshTokenAsync(ended.Browser, spa);

        var done = await AdminCallAsync(HttpMethod.Delete, url);

        Assert.True(done.Status == HttpStatusCode.NoContent, done.Status + " " + done.Body);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(ended.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync(kept.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal("1", await LiveSessionsAsync(userId));
        Assert.Equal("1", await AdminRecordsAsync("session.revoke", target));
        var refreshed = await new Browser(_host).TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = offline, ["client_id"] = spa });
        Assert.Equal(HttpStatusCode.BadRequest, refreshed.StatusCode);
        Assert.Contains("invalid_grant", await refreshed.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Again: nothing left to end, and it succeeds, so that a request repeated after a failure can finish the job.
        Assert.Equal(HttpStatusCode.NoContent, (await AdminCallAsync(HttpMethod.Delete, url)).Status);
        Assert.Equal("1", await LiveSessionsAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-SES-003")]
    [Trait("AS", "AS-SES-22")]
    [Trait("AS", "AS-SES-23")]
    [Trait("Category", "Isolation")]
    public async Task Another_users_or_organizations_session_a_missing_permission_or_step_up_changes_nothing()
    {
        var (userId, username) = await AccountUserAsync();
        var (neighbourId, neighbourName) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        await SignInThroughPortalAsync(neighbourName);
        var session = await SessionIdsAsync(userId);
        var neighbours = await SessionIdsAsync(neighbourId);

        Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(HttpMethod.Delete, SessionsUrl(OrgA, userId, "/" + neighbours))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(HttpMethod.Delete, SessionsUrl(OrgA, userId, "/" + Guid.CreateVersion7()))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(HttpMethod.Delete, SessionsUrl(OrgA, userId, "/not-an-id"))).Status);
        foreach (var (method, tail) in new[] { (HttpMethod.Get, string.Empty), (HttpMethod.Delete, "/" + session), (HttpMethod.Post, ":revoke-all") })
        {
            // Organization B asking about organization A's user: by A's route and by its own.
            Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(method, SessionsUrl(OrgA, userId, tail), "b")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await AdminCallAsync(method, SessionsUrl(OrgB, userId, tail), "b")).Status);
        }

        _access.SteppedUp = false;
        foreach (var (method, tail) in new[] { (HttpMethod.Delete, "/" + session), (HttpMethod.Post, ":revoke-all") })
        {
            var refused = await AdminCallAsync(method, SessionsUrl(OrgA, userId, tail));
            Assert.True(refused.Status == HttpStatusCode.Forbidden && refused.Body.Contains("auth.step_up_required", StringComparison.Ordinal), refused.Status + " " + refused.Body);
        }

        _access.SteppedUp = true;
        _access.Denied.Add("session.revoke");
        Assert.Equal(HttpStatusCode.Forbidden, (await AdminCallAsync(HttpMethod.Delete, SessionsUrl(OrgA, userId, "/" + session))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await AdminCallAsync(HttpMethod.Post, SessionsUrl(OrgA, userId, ":revoke-all"))).Status);

        Assert.Equal(session, await SessionIdsAsync(userId));
        Assert.Equal(neighbours, await SessionIdsAsync(neighbourId));
        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal("0", await AdminRecordsAsync("session.revoke", Guid.Parse(session)));
        Assert.Equal("0", await AdminRecordsAsync("session.revoke_all", userId));
    }

    [Fact]
    [Trait("FR", "FR-SES-003")]
    [Trait("AS", "AS-SES-23")]
    public async Task An_administrator_ends_every_session_and_token_of_a_user_who_can_sign_in_again()
    {
        var (userId, username) = await AccountUserAsync();
        var (_, neighbourName) = await AccountUserAsync();
        var first = await SignInThroughPortalAsync(username);
        var second = await SignInThroughPortalAsync(username);
        var neighbour = await SignInThroughPortalAsync(neighbourName);

        var done = await AdminCallAsync(HttpMethod.Post, SessionsUrl(OrgA, userId, ":revoke-all"));

        Assert.True(done.Status == HttpStatusCode.NoContent, done.Status + " " + done.Body);
        Assert.Equal("0", await LiveSessionsAsync(userId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(first.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(second.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync(neighbour.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM protocol.oidc_tokens WHERE subject = @s AND status = 'valid'", ("s", userId.ToString())));
        Assert.Equal("1", await AdminRecordsAsync("session.revoke_all", userId));
        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync((await SignInThroughPortalAsync(username)).AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
    }
}

/// <summary>Signing out everyone in an organization (FR-SES-013, AS-SES-24..26).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private static string SignOutUrl(Guid org) => $"/admin/v1/organizations/{org}/sessions:revoke-all";

    private async Task<(HttpStatusCode Status, string Body)> SignOutAsync(Guid org, string organization, object? body = null)
    {
        using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };
        using var request = new HttpRequestMessage(HttpMethod.Post, SignOutUrl(org)) { Content = JsonContent.Create(body ?? new { reason = "incident 42" }) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await AdminTokenAsync(organization));
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-24")]
    [Trait("Category", "Isolation")]
    public async Task Signing_out_an_organization_ends_every_session_and_token_of_its_people_and_nobody_elses_and_they_can_sign_in_again()
    {
        var (_, one) = await AccountUserAsync();
        var (_, two) = await AccountUserAsync();
        var first = await SignInThroughPortalAsync(one);
        var second = await SignInThroughPortalAsync(two);
        var spa = await CreateSpaAsync(OrgA, "offline_access");
        var offline = await OfflineRefreshTokenAsync(first.Browser, spa);
        await using var scope = _host.Services.CreateAsyncScope();
        var elsewhere = await scope.ServiceProvider.GetRequiredService<Synvro.Modules.Sessions.Contracts.ISessionService>().CreateAsync(OrgB, Guid.CreateVersion7(), ["pwd"], default);
        await AdminTokenAsync("a"); // a machine client: not part of this

        var perSession = "SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'session.revoke'";
        var recordsBefore = await ScalarAsync(perSession, ("o", OrgA));

        var done = await SignOutAsync(OrgA, "a");

        Assert.True(done.Status == HttpStatusCode.OK, done.Status + " " + done.Body);
        Assert.True(JsonDocument.Parse(done.Body).RootElement.GetProperty("sessions").GetInt32() >= 2);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(first.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(second.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        var refreshed = await new Browser(_host).TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = offline, ["client_id"] = spa });
        Assert.Equal(HttpStatusCode.BadRequest, refreshed.StatusCode);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND revoked_at IS NULL", ("o", OrgA)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'session.revoke_organization' AND outcome = 'success' AND actor_type = 'user'", ("o", OrgA)));
        // Not one record for each of the sessions.
        Assert.Equal(recordsBefore, await ScalarAsync(perSession, ("o", OrgA)));

        // The machine client and the other organization are untouched, and signing in again works.
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await AdminCallAsync(HttpMethod.Get, SessionsUrl(OrgA, Guid.CreateVersion7()))).Status);
        Assert.NotNull(await scope.ServiceProvider.GetRequiredService<Synvro.Modules.Sessions.Contracts.ISessionService>().ValidateAsync(OrgB, elsewhere.Token, default));
        var again = await SignInThroughPortalAsync(one);
        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync(again.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);

        // Run again: it succeeds, and the new sign-in is ended too.
        Assert.Equal(HttpStatusCode.OK, (await SignOutAsync(OrgA, "a")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(again.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-25")]
    [Trait("Category", "Isolation")]
    public async Task Without_the_permission_a_step_up_or_a_reason_or_for_another_organization_nobody_is_signed_out()
    {
        var (_, one) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(one);

        _access.Denied.Add("session.revoke_all");
        Assert.Equal(HttpStatusCode.Forbidden, (await SignOutAsync(OrgA, "a")).Status);
        _access.Denied.Clear();
        _access.SteppedUp = false;
        var refused = await SignOutAsync(OrgA, "a");
        Assert.True(refused.Status == HttpStatusCode.Forbidden && refused.Body.Contains("auth.step_up_required", StringComparison.Ordinal), refused.Body);
        _access.SteppedUp = true;
        var noReason = await SignOutAsync(OrgA, "a", new { reason = " " });
        Assert.True(noReason.Status == HttpStatusCode.UnprocessableEntity && noReason.Body.Contains("session.reason_required", StringComparison.Ordinal), noReason.Status + noReason.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await SignOutAsync(OrgA, "b")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SignOutAsync(OrgB, "a")).Status);

        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-26")]
    public async Task A_sign_in_from_before_the_sign_out_stays_refused_even_if_the_sweep_missed_it()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<Synvro.Modules.Sessions.Contracts.ISessionService>();
        var user = Guid.CreateVersion7();
        var before = await sessions.CreateAsync(OrgA, user, ["pwd"], default);
        await Task.Delay(20);

        Assert.Equal(HttpStatusCode.OK, (await SignOutAsync(OrgA, "a")).Status);
        // A session that a concurrent sign-in made, or a sweep that failed halfway, would leave behind.
        await ScalarAsync("UPDATE sessions.sessions SET revoked_at = NULL WHERE id = @s RETURNING 1", ("s", before.Session.SessionId));

        Assert.Null(await sessions.ValidateAsync(OrgA, before.Token, default));
        Assert.False(await sessions.IsWithinLifetimeAsync(OrgA, before.Session.SessionId, default));
        var after = await sessions.CreateAsync(OrgA, user, ["pwd"], default);
        Assert.NotNull(await sessions.ValidateAsync(OrgA, after.Token, default));
    }
}
