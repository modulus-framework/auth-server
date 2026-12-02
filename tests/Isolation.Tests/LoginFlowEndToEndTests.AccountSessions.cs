using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;

namespace Synvro.Isolation.Tests;

/// <summary><c>/account/v1/sessions</c> (FR-SES-003): a person lists and ends their own sessions through the Account Portal's token, on the real stack.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private async Task<(HttpStatusCode Status, string Body)> SessionsCallAsync(string? token, HttpMethod method, string path)
    {
        var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://a.auth.localhost") };
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static List<JsonElement> Items(string body) => [.. JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray().Select(e => e.Clone())];

    [Fact]
    [Trait("FR", "FR-SES-003")]
    [Trait("AS", "AS-SES-04")]
    public async Task A_person_lists_only_their_own_live_sessions_and_marks_the_one_behind_the_token()
    {
        var (_, username) = await AccountUserAsync();
        var (neighbourId, neighbourName) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var elsewhere = await SignInThroughPortalAsync(username);
        await SignInThroughPortalAsync(neighbourName);

        var listed = await SessionsCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/sessions");

        Assert.Equal(HttpStatusCode.OK, listed.Status);
        var items = Items(listed.Body);
        Assert.Equal(2, items.Count);
        Assert.Single(items, i => i.GetProperty("current").GetBoolean());
        Assert.All(items, i => Assert.Equal("Active", i.GetProperty("status").GetString()));
        Assert.All(items, i => Assert.True(i.TryGetProperty("createdAt", out _) && i.TryGetProperty("lastSeenAt", out _) && i.TryGetProperty("idleExpiresAt", out _) && i.TryGetProperty("absoluteExpiresAt", out _)));
        Assert.DoesNotContain(await ScalarAsync("SELECT id::text FROM sessions.sessions WHERE user_id = @u", ("u", neighbourId)), listed.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(null, HttpMethod.Get, "/account/v1/sessions")).Status);

        // Nothing about the device or place is stored yet, so none is shown (AS-SES-05).
        Assert.DoesNotContain("location", listed.Body, StringComparison.Ordinal);
        _ = elsewhere;
    }

    [Fact]
    [Trait("FR", "FR-SES-003")]
    [Trait("AS", "AS-SES-04")]
    public async Task A_person_ends_another_of_their_sessions_and_its_tokens_stop_but_not_the_current_one_or_anyone_elses()
    {
        var (userId, username) = await AccountUserAsync();
        var (neighbourId, neighbourName) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var elsewhere = await SignInThroughPortalAsync(username);
        var neighbour = await SignInThroughPortalAsync(neighbourName);
        var others = Items((await SessionsCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Body).Single(i => !i.GetProperty("current").GetBoolean()).GetProperty("id").GetString()!;
        var current = Items((await SessionsCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Body).Single(i => i.GetProperty("current").GetBoolean()).GetProperty("id").GetString()!;
        var neighbours = await ScalarAsync("SELECT id::text FROM sessions.sessions WHERE user_id = @u", ("u", neighbourId));

        Assert.Equal(HttpStatusCode.NotFound, (await SessionsCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/sessions/" + neighbours)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SessionsCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/sessions/" + Guid.NewGuid())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SessionsCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/sessions/not-an-id")).Status);
        var self = await SessionsCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/sessions/" + current);
        Assert.True(self.Status == HttpStatusCode.UnprocessableEntity && self.Body.Contains("session.current", StringComparison.Ordinal), self.Status + " " + self.Body);

        var ended = await SessionsCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/sessions/" + others);

        Assert.Equal(HttpStatusCode.NoContent, ended.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(elsewhere.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync(neighbour.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'session.end' AND actor_id = @u AND target_id = @t", ("o", OrgA), ("u", userId), ("t", others)));
        Assert.Equal(HttpStatusCode.NotFound, (await SessionsCallAsync(mine.AccessToken, HttpMethod.Delete, "/account/v1/sessions/" + others)).Status);
    }

    [Fact]
    [Trait("FR", "FR-SES-003")]
    [Trait("AS", "AS-SES-04")]
    public async Task A_person_ends_all_their_other_sessions_and_keeps_the_one_they_are_in()
    {
        var (userId, username) = await AccountUserAsync();
        var (_, neighbourName) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var second = await SignInThroughPortalAsync(username);
        var third = await SignInThroughPortalAsync(username);
        var neighbour = await SignInThroughPortalAsync(neighbourName);

        var done = await SessionsCallAsync(mine.AccessToken, HttpMethod.Post, "/account/v1/sessions:revoke-all");

        Assert.Equal(HttpStatusCode.NoContent, done.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(second.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(third.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Single(Items((await SessionsCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Body));
        Assert.Equal(HttpStatusCode.OK, (await SessionsCallAsync(neighbour.AccessToken, HttpMethod.Get, "/account/v1/sessions")).Status);
        Assert.Equal("1", await LiveSessionsAsync(userId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SessionsCallAsync(null, HttpMethod.Post, "/account/v1/sessions:revoke-all")).Status);
    }
}
