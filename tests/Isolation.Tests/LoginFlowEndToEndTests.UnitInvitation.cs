using System.Net;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UnitsGroups.Application;

namespace Synvro.Isolation.Tests;

/// <summary>Unit invitations on the real pages and stores (FR-ORG-002, AS-ORG-03).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private async Task<(Browser Browser, Guid User)> SignedInWithAddressAsync(string address, bool verified = true)
    {
        var username = "inv-" + Guid.NewGuid().ToString("N")[..8];
        var user = await SeedUserAsync(OrgA, username);
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (gen_random_uuid(), @org, @id, @e, upper(@e), true, CASE WHEN @v THEN now() END)", ("org", OrgA), ("id", user), ("e", address), ("v", verified));
        var (_, browser) = await SignInAsync(await CreateSpaAsync(OrgA), username, Pkce().Challenge);
        return (browser, user);
    }

    private async Task<string> InvitationLinkAsync(Guid unit, string address, string role = "member")
    {
        await OkAsync(OrgA, new InviteToUnitCommand(unit, address, role));
        var mail = _mail.Sent.Last(m => m.TemplateKey == TemplateKeys.UnitInvitation);
        Assert.Equal(address, mail.Recipient);
        return new Uri(mail.Variables["link"]).PathAndQuery;
    }

    private static async Task<HttpResponseMessage> JoinAsync(Browser browser, string link)
    {
        var page = await (await browser.GetAsync(link)).Content.ReadAsStringAsync();
        return await browser.PostAsync("/auth/accept-unit-invitation", new Dictionary<string, string> { ["csrf"] = CsrfField().Match(page).Groups[1].Value, ["token"] = link[(link.IndexOf('=', StringComparison.Ordinal) + 1)..] });
    }

    private Task<string> MembershipAsync(Guid unit, Guid user) =>
        ScalarAsync("SELECT coalesce((SELECT role FROM units.unit_members WHERE unit_id = @u AND user_id = @p), '')", ("u", unit), ("p", user));

    [Fact]
    [Trait("FR", "FR-ORG-002")]
    [Trait("AS", "AS-ORG-03")]
    public async Task An_invitation_is_used_once_by_the_account_with_the_invited_address_only()
    {
        var address = "a" + Guid.NewGuid().ToString("N")[..8] + "@x.example";
        var unit = await OkAsync(OrgA, new CreateUnitCommand(null, "Unit " + address));
        var link = await InvitationLinkAsync(unit.Id, address);

        // Not signed in: to the login, and back here afterwards.
        var anonymous = await new Browser(_host).GetAsync(link);
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.StartsWith("/auth/login?return_url=", anonymous.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await new Browser(_host).GetAsync(anonymous.Headers.Location.OriginalString)).StatusCode);

        // Another address, and the invited one not yet verified: refused, on the page and on the post.
        foreach (var (other, stranger) in new[] { await SignedInWithAddressAsync("b" + address), await SignedInWithAddressAsync("c" + address, verified: false) })
        {
            var page = await (await other.GetAsync(link)).Content.ReadAsStringAsync();
            Assert.Contains("Invitation not valid", page, StringComparison.Ordinal);
            Assert.DoesNotContain(unit.Name, page, StringComparison.Ordinal);
            var csrfPage = await (await other.GetAsync("/auth/login?return_url=" + Uri.EscapeDataString(link))).Content.ReadAsStringAsync();
            var post = await other.PostAsync("/auth/accept-unit-invitation", new Dictionary<string, string> { ["csrf"] = CsrfField().Match(csrfPage).Groups[1].Value, ["token"] = link[(link.IndexOf('=', StringComparison.Ordinal) + 1)..] });
            Assert.Contains("Invitation not valid", await post.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(string.Empty, await MembershipAsync(unit.Id, stranger));
        }

        var (invited, user) = await SignedInWithAddressAsync(address.ToUpperInvariant());
        var joined = await JoinAsync(invited, link);
        Assert.Contains("You have joined", await joined.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("member", await MembershipAsync(unit.Id, user));
        Assert.Contains("Invitation not valid", await (await invited.GetAsync(link)).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'unit.invitation.accept' AND actor_id = @a", ("o", OrgA), ("a", user)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-002")]
    [Trait("AS", "AS-ORG-03")]
    public async Task An_expired_revoked_or_replaced_invitation_and_a_disabled_unit_let_nobody_in()
    {
        var address = "e" + Guid.NewGuid().ToString("N")[..8] + "@x.example";
        var (browser, user) = await SignedInWithAddressAsync(address);
        var unit = await OkAsync(OrgA, new CreateUnitCommand(null, "Unit " + address));
        async Task<bool> RefusedAsync(string link) => (await (await browser.GetAsync(link)).Content.ReadAsStringAsync()).Contains("Invitation not valid", StringComparison.Ordinal);

        var expired = await InvitationLinkAsync(unit.Id, address);
        Assert.Equal("unit.invitation_recent", (await SendAsync(OrgA, new InviteToUnitCommand(unit.Id, address, "member"))).Error.Code);
        await ExecAsync("UPDATE units.unit_invitations SET expires_at = now() - interval '1 second', created_at = now() - interval '10 minutes' WHERE unit_id = @u", ("u", unit.Id));
        Assert.True(await RefusedAsync(expired));

        var replaced = await InvitationLinkAsync(unit.Id, address);
        await ExecAsync("UPDATE units.unit_invitations SET created_at = now() - interval '10 minutes' WHERE unit_id = @u", ("u", unit.Id));
        var sent = await OkAsync(OrgA, new InviteToUnitCommand(unit.Id, address, null));
        Assert.True(await RefusedAsync(replaced));
        var current = new Uri(_mail.Sent.Last(m => m.TemplateKey == TemplateKeys.UnitInvitation).Variables["link"]).PathAndQuery;

        await OkAsync(OrgA, PatchUnitCommand.SetDisabled(unit.Id, true));
        Assert.True(await RefusedAsync(current));
        await OkAsync(OrgA, PatchUnitCommand.SetDisabled(unit.Id, false));
        Assert.False(await RefusedAsync(current));
        await OkAsync(OrgA, new RevokeUnitInvitationCommand(unit.Id, sent.Id));
        Assert.True(await RefusedAsync(current));
        Assert.Equal(string.Empty, await MembershipAsync(unit.Id, user));
    }

    [Fact]
    [Trait("FR", "FR-ORG-002")]
    public async Task Joining_as_a_member_does_not_end_a_unit_administration()
    {
        var address = "f" + Guid.NewGuid().ToString("N")[..8] + "@x.example";
        var (browser, user) = await SignedInWithAddressAsync(address);
        var unit = await OkAsync(OrgA, new CreateUnitCommand(null, "Unit " + address));
        var asAdmin = await InvitationLinkAsync(unit.Id, address, "unit-admin");
        await JoinAsync(browser, asAdmin);
        Assert.Equal("unit-admin", await MembershipAsync(unit.Id, user));

        await JoinAsync(browser, await InvitationLinkAsync(unit.Id, address));
        Assert.Equal("unit-admin", await MembershipAsync(unit.Id, user));
    }
}
