using System.Net;
using System.Net.Http.Json;

namespace Synvro.Isolation.Tests;

/// <summary>Approving a confirmed registration (FR-USR-002).</summary>
public sealed partial class InvitationAdminApiTests
{
    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-03")]
    public async Task A_confirmed_registration_is_shown_as_waiting_and_is_activated_but_not_invited()
    {
        _permissions.Granted.Add("user.activate");
        var a = Client("ia");
        var (user, _) = await SeedPendingAsync(OrgA);
        var read = $"/admin/v1/organizations/{OrgA}/users/{user}";
        var activate = read + ":activate";

        // Pending without a confirmed registration is not something to approve.
        Assert.False((await JsonAsync(await a.GetAsync(read))).GetProperty("awaitingApproval").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync(activate, new { reason = "approved" })).StatusCode);

        await ExecAsync("UPDATE users.user_emails SET verified_at = now() WHERE user_id = @u", ("u", user));
        await ExecAsync(
            "INSERT INTO users.registration_tokens (id, organization_id, user_id, email_normalized, token_hash, created_at, expires_at, used_at) VALUES (@id, @o, @u, 'x@mail.example', @h, now(), now(), now())",
            ("id", Guid.CreateVersion7()), ("o", OrgA), ("u", user), ("h", Guid.NewGuid().ToByteArray()));

        Assert.True((await JsonAsync(await a.GetAsync(read))).GetProperty("awaitingApproval").GetBoolean());
        // An invitation would activate without the permission to activate.
        Assert.Equal("invitation.not_invitable", (await JsonAsync(await a.PostAsync(Url(OrgA, user), null))).GetProperty("code").GetString());

        Task<long> ApprovedEventsAsync() => CountAsync(
            "SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.registration_approved' AND payload->'data'->>'UserId' = @u", ("o", OrgA), ("u", user.ToString()));
        Assert.Equal(0, await ApprovedEventsAsync());
        var approved = await a.PostAsJsonAsync(activate, new { reason = "approved" });
        Assert.Equal("Active", (await JsonAsync(approved)).GetProperty("status").GetString());
        Assert.False((await JsonAsync(await a.GetAsync(read))).GetProperty("awaitingApproval").GetBoolean());
        Assert.Equal(1, await ApprovedEventsAsync());
    }
}
