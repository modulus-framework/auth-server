using System.Net;
using System.Text.Json;

namespace Synvro.Isolation.Tests;

/// <summary><c>/account/v1/profile</c> (FR-ACC-001, FR-USR-001): a person reads and edits their own display name, locale and time zone through the Account Portal's token.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    [Fact]
    [Trait("FR", "FR-ACC-001")]
    [Trait("AS", "AS-ACC-01")]
    public async Task A_person_reads_only_their_own_profile()
    {
        var (_, username) = await AccountUserAsync();
        var (_, neighbourName) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);

        var read = await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/profile");

        Assert.Equal(HttpStatusCode.OK, read.Status);
        var profile = JsonDocument.Parse(read.Body).RootElement;
        Assert.Equal(username, profile.GetProperty("username").GetString());
        Assert.DoesNotContain(neighbourName, read.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await MfaCallAsync(null, HttpMethod.Get, "/account/v1/profile")).Status);
    }

    [Fact]
    [Trait("FR", "FR-ACC-001")]
    [Trait("AS", "AS-ACC-01")]
    public async Task A_person_edits_their_own_display_name_locale_and_time_zone_and_it_is_audited()
    {
        var (userId, username) = await AccountUserAsync();
        var (neighbourId, _) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var neighbourBefore = await ScalarAsync("SELECT coalesce(display_name,'') || '|' || coalesce(locale,'') || '|' || coalesce(timezone,'') FROM users.users WHERE id = @u", ("u", neighbourId));

        var edit = await MfaCallAsync(mine.AccessToken, HttpMethod.Patch, "/account/v1/profile", new { displayName = "Ada Lovelace", locale = "de", timezone = "Europe/Berlin" });

        Assert.Equal(HttpStatusCode.OK, edit.Status);
        var after = JsonDocument.Parse((await MfaCallAsync(mine.AccessToken, HttpMethod.Get, "/account/v1/profile")).Body).RootElement;
        Assert.Equal("Ada Lovelace", after.GetProperty("displayName").GetString());
        Assert.Equal("de", after.GetProperty("locale").GetString());
        Assert.Equal("Europe/Berlin", after.GetProperty("timezone").GetString());
        // Who the actor is comes from the host's own middleware, which this test host does not run: scripts/compose-account-check.py checks it on the real host.
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'user.profile.update' AND target_type = 'user' AND target_id = @t", ("o", OrgA), ("t", userId.ToString())));
        Assert.Equal(neighbourBefore, await ScalarAsync("SELECT coalesce(display_name,'') || '|' || coalesce(locale,'') || '|' || coalesce(timezone,'') FROM users.users WHERE id = @u", ("u", neighbourId)));
    }

    [Fact]
    [Trait("FR", "FR-ACC-001")]
    public async Task A_person_cannot_change_their_username_or_email_or_give_a_time_zone_that_does_not_exist_here()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);

        var email = await MfaCallAsync(mine.AccessToken, HttpMethod.Patch, "/account/v1/profile", new { email = "someone@example.com" });
        var name = await MfaCallAsync(mine.AccessToken, HttpMethod.Patch, "/account/v1/profile", new { username = "root" });
        var zone = await MfaCallAsync(mine.AccessToken, HttpMethod.Patch, "/account/v1/profile", new { timezone = "Not/AZone" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, email.Status);
        Assert.Contains("user.field_unsupported", email.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, name.Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, zone.Status);
        Assert.Contains("user.timezone_invalid", zone.Body, StringComparison.Ordinal);
        Assert.Equal(username, await ScalarAsync("SELECT username FROM users.users WHERE id = @u", ("u", userId)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'user.profile.update' AND actor_id = @u", ("o", OrgA), ("u", userId)));
    }
}
