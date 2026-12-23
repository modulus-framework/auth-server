using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Account deletion and data export (FR-USR-009; <c>proposal-account-deletion-export.md</c>, accepted 2026-12-14) on the real stack.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private const string DeletionPath = "/account/v1/deletion-request";
    private const string ExportPath = "/account/v1/data-export";

    private static object Deletion(string? password = Password, string? code = null, bool confirm = true) => new { confirm, currentPassword = password, code };

    private Task<string> RequestsAsync(Guid user) => OfUserAsync("SELECT count(*) FROM users.deletion_requests WHERE organization_id = @o AND user_id = @u AND cancelled_at IS NULL AND completed_at IS NULL", user);

    private Task<string> StatusOfAsync(Guid user) => OfUserAsync("SELECT status FROM users.users WHERE organization_id = @o AND id = @u", user);

    private Task<string> EventsAsync(string type, Guid user) =>
        ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = @type AND payload->'data'->>'UserId' = @u", ("o", OrgA), ("type", type), ("u", user.ToString()));

    private Task<string> AuditedAsync(string action, Guid target) =>
        ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = @a AND target_id = @t", ("o", OrgA), ("a", action), ("t", target.ToString()));

    private Task DueAsync(Guid user) => ExecAsync("UPDATE users.deletion_requests SET scheduled_for = now() - interval '1 minute' WHERE user_id = @u", ("u", user));

    private Task<int> RunDeletionJobAsync() => _host.Services.GetRequiredService<AccountDeletionJob>().RunOnceAsync(default);

    private async Task GiveEmailAsync(Guid user, string address) =>
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@id, @o, @u, @e, @e, true, now())", ("id", Guid.CreateVersion7()), ("o", OrgA), ("u", user), ("e", address));

    private async Task AssignRoleAsync(Guid user, string role) =>
        await ExecAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @o, 'user', @u, @r, @u)", ("id", Guid.CreateVersion7()), ("o", OrgA), ("u", user), ("r", role));

    /// <summary>Puts the person into one unit and one group of module 005.</summary>
    private async Task JoinAsync(Guid user, string name)
    {
        var (unit, group) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await ExecAsync("INSERT INTO units.units (id, organization_id, name, status, depth, path) VALUES (@id, @o, @n, 'Active', 1, '/' || @id::text || '/')", ("id", unit), ("o", OrgA), ("n", name + " unit"));
        await ExecAsync("INSERT INTO units.unit_members (unit_id, organization_id, user_id, role) VALUES (@id, @o, @u, 'member')", ("id", unit), ("o", OrgA), ("u", user));
        await ExecAsync("INSERT INTO units.groups (id, organization_id, name, depth, path) VALUES (@id, @o, @n, 1, '/' || @id::text || '/')", ("id", group), ("o", OrgA), ("n", name + " group"));
        await ExecAsync("INSERT INTO units.group_members (group_id, organization_id, user_id) VALUES (@id, @o, @u)", ("id", group), ("o", OrgA), ("u", user));
    }

    private Task<string> MembershipsAsync(Guid user) =>
        OfUserAsync("SELECT ((SELECT count(*) FROM units.unit_members WHERE organization_id = @o AND user_id = @u) + (SELECT count(*) FROM units.group_members WHERE organization_id = @o AND user_id = @u))::text", user);

    /// <summary>Sets up an authenticator through the account API; returns the recovery codes.</summary>
    private async Task<List<string>> EnrolAsync(string token, Guid user)
    {
        Assert.Equal(HttpStatusCode.OK, (await MfaCallAsync(token, HttpMethod.Post, "/account/v1/mfa/totp:begin")).Status);
        var secret = await PendingSecretAsync(OrgA, user);
        var confirmed = await MfaCallAsync(token, HttpMethod.Post, "/account/v1/mfa/totp:activate", new { code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) });
        Assert.Equal(HttpStatusCode.OK, confirmed.Status);
        return [.. JsonDocument.Parse(confirmed.Body).RootElement.GetProperty("codes").EnumerateArray().Select(c => c.GetString()!)];
    }

    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-47")]
    public async Task A_request_needs_the_password_and_schedules_fourteen_days_ends_other_sessions_and_is_audited()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var other = await SignInThroughPortalAsync(username);

        var done = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion());

        Assert.True(done.Status == HttpStatusCode.Accepted, done.Status + " " + done.Body);
        var pending = JsonDocument.Parse(done.Body).RootElement;
        var requested = pending.GetProperty("requestedAt").GetDateTimeOffset();
        Assert.Equal(TimeSpan.FromDays(14), pending.GetProperty("scheduledFor").GetDateTimeOffset() - requested);
        Assert.Equal("1", await LiveSessionsAsync(userId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.Browser.GetAsync("/auth/account/security")).StatusCode);
        Assert.Equal("Active", await StatusOfAsync(userId));
        Assert.Equal("1", await AuditedAsync("user.deletion.request", userId));
        Assert.Equal("1", await EventsAsync("user.deletion_requested", userId));

        // A repeat keeps the first date.
        var again = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion());
        Assert.Equal(HttpStatusCode.Accepted, again.Status);
        Assert.Equal(pending.GetProperty("scheduledFor").GetDateTimeOffset(), JsonDocument.Parse(again.Body).RootElement.GetProperty("scheduledFor").GetDateTimeOffset());
        Assert.Equal("1", await EventsAsync("user.deletion_requested", userId));
    }

    [Theory]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-47")]
    [InlineData(null, true, "user.current_password_wrong")]
    [InlineData("wrong-password-123", true, "user.current_password_wrong")]
    [InlineData(Password, false, "validation.failed")]
    public async Task A_request_without_the_password_or_the_confirmation_stores_nothing(string? password, bool confirm, string code)
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);

        var refused = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion(password, confirm: confirm));

        Assert.True(refused.Status == HttpStatusCode.UnprocessableEntity, refused.Status + " " + refused.Body);
        Assert.Contains(code, refused.Body, StringComparison.Ordinal);
        Assert.Equal("0", await RequestsAsync(userId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await MfaCallAsync(null, HttpMethod.Post, DeletionPath, Deletion())).Status);
    }

    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-47")]
    public async Task With_an_authenticator_a_request_needs_a_code()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var codes = await EnrolAsync(mine.AccessToken, userId);

        foreach (var code in new[] { null, "000000" })
        {
            var refused = await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion(code: code));
            Assert.True(refused.Status == HttpStatusCode.UnprocessableEntity, refused.Status + " " + refused.Body);
            Assert.Contains("mfa.code_invalid", refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal("0", await RequestsAsync(userId));
        Assert.Equal(HttpStatusCode.Accepted, (await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion(code: codes[0]))).Status);
    }

    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-48")]
    public async Task A_request_is_shown_and_can_be_cancelled()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);

        var none = await MfaCallAsync(mine.AccessToken, HttpMethod.Get, DeletionPath);
        Assert.Equal(HttpStatusCode.NotFound, none.Status);
        Assert.Contains("user.deletion_not_requested", none.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await MfaCallAsync(mine.AccessToken, HttpMethod.Delete, DeletionPath)).Status);

        await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion());
        Assert.Equal(HttpStatusCode.OK, (await MfaCallAsync(mine.AccessToken, HttpMethod.Get, DeletionPath)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await MfaCallAsync(mine.AccessToken, HttpMethod.Delete, DeletionPath)).Status);

        Assert.Equal(HttpStatusCode.NotFound, (await MfaCallAsync(mine.AccessToken, HttpMethod.Get, DeletionPath)).Status);
        Assert.Equal("1", await AuditedAsync("user.deletion.cancel", userId));
        await DueAsync(userId);
        await RunDeletionJobAsync();
        Assert.Equal("Active", await StatusOfAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-49")]
    public async Task The_only_owner_and_a_platform_administrator_may_not_delete_themselves()
    {
        var (ownerId, ownerName) = await AccountUserAsync();
        var owner = await SignInThroughPortalAsync(ownerName);
        _owners.Holders.Add((OrgA, ownerId));
        var (adminId, adminName) = await AccountUserAsync();
        var admin = await SignInThroughPortalAsync(adminName);
        _platformAdmins.Active.Add((OrgA, adminId));

        var last = await MfaCallAsync(owner.AccessToken, HttpMethod.Post, DeletionPath, Deletion());
        var platform = await MfaCallAsync(admin.AccessToken, HttpMethod.Post, DeletionPath, Deletion());

        Assert.True(last.Status == HttpStatusCode.Conflict, last.Status + " " + last.Body);
        Assert.Contains("owner.last_owner", last.Body, StringComparison.Ordinal);
        Assert.True(platform.Status == HttpStatusCode.Conflict, platform.Status + " " + platform.Body);
        Assert.Contains("account.platform_admin", platform.Body, StringComparison.Ordinal);
        Assert.Equal("0", await RequestsAsync(ownerId));
        Assert.Equal("0", await RequestsAsync(adminId));
    }

    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-50")]
    [Trait("AS", "AS-USR-14")]
    public async Task After_the_date_the_personal_data_is_removed_and_nobody_elses()
    {
        var (userId, username) = await AccountUserAsync();
        var (neighbourId, neighbourName) = await AccountUserAsync();
        var address = username + "@mail.example";
        await GiveEmailAsync(userId, address);
        await GiveEmailAsync(neighbourId, neighbourName + "@mail.example");
        await AssignRoleAsync(userId, "auditor");
        await AssignRoleAsync(neighbourId, "auditor");
        await JoinAsync(userId, username);
        await JoinAsync(neighbourId, neighbourName);
        var mine = await SignInThroughPortalAsync(username);
        var codes = await EnrolAsync(mine.AccessToken, userId);
        var neighbourHash = await StoredHashAsync(neighbourId);
        await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion(code: codes[0]));

        await RunDeletionJobAsync();
        Assert.Equal("Active", await StatusOfAsync(userId)); // not yet due

        await DueAsync(userId);
        await RunDeletionJobAsync();

        Assert.Equal("Deleted", await StatusOfAsync(userId));
        Assert.Equal($"deleted-{userId}|||||{{}}", await OfUserAsync("SELECT username || '|' || coalesce(display_name,'') || '|' || coalesce(locale,'') || '|' || coalesce(timezone,'') || '|' || coalesce(status_reason,'') || '|' || attributes_jsonb::text FROM users.users WHERE organization_id = @o AND id = @u", userId));
        Assert.Equal("0", await OfUserAsync("SELECT count(*) FROM users.user_emails WHERE organization_id = @o AND user_id = @u AND (email LIKE '%mail.example' OR email_normalized LIKE '%mail.example' OR verified_at IS NOT NULL)", userId));
        foreach (var table in new[] { "mfa.totp_factors", "mfa.recovery_codes", "users.password_history", "users.known_browsers" })
        {
            Assert.True("0" == await OfUserAsync($"SELECT count(*) FROM {table} WHERE organization_id = @o AND user_id = @u", userId), table);
        }

        Assert.Equal("0", await OfUserAsync("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND subject_type = 'user' AND subject_id = @u", userId));
        Assert.Equal("0", await LiveSessionsAsync(userId));
        Assert.False(await SignsInAsync(username, Password));
        Assert.Equal("1", await EventsAsync("user.deleted", userId));
        Assert.Equal("1", await AuditedAsync("user.delete", userId));
        Assert.Equal("0", await MembershipsAsync(userId));
        // The neighbour keeps everything.
        Assert.Equal("2", await MembershipsAsync(neighbourId));
        Assert.Equal("Active", await StatusOfAsync(neighbourId));
        Assert.Equal(neighbourHash, await StoredHashAsync(neighbourId));
        Assert.Equal("1", await OfUserAsync("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND subject_id = @u", neighbourId));
        Assert.True(await SignsInAsync(neighbourName, Password));

        // Done once: another run changes nothing.
        await RunDeletionJobAsync();
        Assert.Equal("1", await EventsAsync("user.deleted", userId));
    }

    // ----- AS-USR-54: applications are told when a deleted person's session ends -----
    private Task<string> PendingLogoutsAsync(Guid user) => ScalarAsync("SELECT count(*) FROM protocol.pending_logouts WHERE subject = @u", ("u", user.ToString()));

    private Task<int> SignPendingLogoutsAsync() => _host.Services.GetRequiredService<Synvro.Modules.Protocol.Infrastructure.DeletionLogoutSigner>().RunOnceAsync(default);

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    [Trait("AS", "AS-USR-54")]
    public async Task A_deleted_persons_live_session_is_recorded_by_the_worker_and_signed_out_at_its_applications_by_the_web_host()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        var sessionId = await ScalarAsync("SELECT id::text FROM sessions.sessions WHERE user_id = @u AND revoked_at IS NULL", ("u", userId));
        await ExecAsync("UPDATE apps.applications SET backchannel_logout_uri = 'https://rp.example/bcl' WHERE organization_id = @o AND system_purpose = 'account-portal'", ("o", OrgA));
        const string Queued = "SELECT count(*) FROM protocol.backchannel_logout_deliveries WHERE session_id = @s::uuid";
        Assert.Equal(HttpStatusCode.Accepted, (await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion())).Status);
        await DueAsync(userId);

        await RunDeletionJobAsync();

        // The job has no key: it only notes what has to be told.
        Assert.Equal("Deleted", await StatusOfAsync(userId));
        Assert.Equal("1", await PendingLogoutsAsync(userId));
        Assert.Equal("0", await ScalarAsync(Queued, ("s", sessionId)));

        Assert.True(await SignPendingLogoutsAsync() >= 1); // other tests of the class leave notices too

        Assert.Equal("0", await PendingLogoutsAsync(userId));
        var token = await ScalarAsync("SELECT logout_token FROM protocol.backchannel_logout_deliveries WHERE session_id = @s::uuid AND status = 'Pending'", ("s", sessionId));
        var claims = JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(token.Split('.')[1])).RootElement;
        Assert.Equal((userId.ToString(), sessionId, "https://a.auth.localhost/"), (claims.GetProperty("sub").GetString(), claims.GetProperty("sid").GetString(), claims.GetProperty("iss").GetString()));
        Assert.Equal(0, await SignPendingLogoutsAsync());
        Assert.Equal("1", await ScalarAsync(Queued, ("s", sessionId)));
    }

    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-50")]
    public async Task A_due_request_waits_for_a_legal_hold_and_while_the_user_is_the_only_owner()
    {
        var (userId, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        await MfaCallAsync(mine.AccessToken, HttpMethod.Post, DeletionPath, Deletion());
        await DueAsync(userId);

        _holds.Held.Add(OrgA);
        await RunDeletionJobAsync();
        Assert.Equal("Active", await StatusOfAsync(userId));

        _holds.Held.Clear();
        _owners.Holders.Add((OrgA, userId));
        await RunDeletionJobAsync();
        Assert.Equal("Active", await StatusOfAsync(userId));
        Assert.Equal("1", await RequestsAsync(userId));

        _owners.Holders.Clear();
        await RunDeletionJobAsync();
        Assert.Equal("Deleted", await StatusOfAsync(userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-51")]
    public async Task An_export_holds_the_persons_own_data_and_no_secret_and_only_they_can_download_it()
    {
        var (userId, username) = await AccountUserAsync();
        var (neighbourId, neighbourName) = await AccountUserAsync();
        var address = username + "@mail.example";
        await JoinAsync(userId, username);
        await JoinAsync(neighbourId, neighbourName);
        await GiveEmailAsync(userId, address);
        await AssignRoleAsync(userId, "auditor");
        var mine = await SignInThroughPortalAsync(username);
        var codes = await EnrolAsync(mine.AccessToken, userId);
        var neighbour = await SignInThroughPortalAsync(neighbourName);

        var asked = await MfaCallAsync(mine.AccessToken, HttpMethod.Get, ExportPath);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Status + " " + asked.Body);
        var job = JsonDocument.Parse(asked.Body).RootElement.GetProperty("jobId").GetGuid();

        var download = await MfaCallAsync(mine.AccessToken, HttpMethod.Get, $"{ExportPath}/{job}");

        Assert.True(download.Status == HttpStatusCode.OK, download.Status + " " + download.Body);
        var document = JsonDocument.Parse(download.Body).RootElement;
        Assert.Equal(username, document.GetProperty("profile").GetProperty("username").GetString());
        Assert.Contains(address, document.GetProperty("emails").GetRawText(), StringComparison.Ordinal);
        Assert.Contains("auditor", document.GetProperty("roles").GetRawText(), StringComparison.Ordinal);
        Assert.Contains(username + " unit", document.GetProperty("memberships").GetRawText(), StringComparison.Ordinal);
        Assert.Contains(username + " group", document.GetProperty("memberships").GetRawText(), StringComparison.Ordinal);
        Assert.Contains("totp", document.GetProperty("authenticator").GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(0, document.GetProperty("sessions").GetArrayLength());
        Assert.NotEqual(0, document.GetProperty("activity").GetArrayLength());
        Assert.Equal(JsonValueKind.Array, document.GetProperty("consents").ValueKind);
        Assert.DoesNotContain(neighbourName, download.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(await StoredHashAsync(userId), download.Body, StringComparison.Ordinal);
        Assert.All(codes, c => Assert.DoesNotContain(c, download.Body, StringComparison.Ordinal));
        Assert.DoesNotContain(mine.AccessToken, download.Body, StringComparison.Ordinal);

        var theirs = await MfaCallAsync(neighbour.AccessToken, HttpMethod.Get, $"{ExportPath}/{job}");
        Assert.Equal(HttpStatusCode.NotFound, theirs.Status);
        Assert.Contains("user.export_not_found", theirs.Body, StringComparison.Ordinal);
        await ExecAsync("UPDATE users.data_exports SET expires_at = now() - interval '1 second' WHERE id = @id", ("id", job));
        Assert.Equal(HttpStatusCode.NotFound, (await MfaCallAsync(mine.AccessToken, HttpMethod.Get, $"{ExportPath}/{job}")).Status);
        Assert.Equal("1", await AuditedAsync("user.data_export.request", userId));
        Assert.Equal("1", await AuditedAsync("user.data_export.download", userId));
    }

    [Fact]
    [Trait("FR", "FR-USR-009")]
    [Trait("AS", "AS-USR-51")]
    public async Task A_sixth_export_in_a_day_is_refused()
    {
        var (_, username) = await AccountUserAsync();
        var mine = await SignInThroughPortalAsync(username);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await MfaCallAsync(mine.AccessToken, HttpMethod.Get, ExportPath)).Status);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await MfaCallAsync(mine.AccessToken, HttpMethod.Get, ExportPath)).Status);
    }
}
