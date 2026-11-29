using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Sending and accepting the invitation of an owner recovery (FR-RLM-009; AS-RLM-23, 24, 26, 28 and the owner's decision on an address that already has a user, spec 001
/// section 9). Real commands, Worker job, outbox, consumers, mail queue, pages, roles and audit store. Faked: who calls, the platform roles, which organization is the
/// Platform Organization, and the sign-in session.
/// </summary>
public sealed partial class OwnerInvitationEndToEndTests
{
    private const string Accepted = "You are now an owner";
    private const string OtherAccount = "different account";

    private readonly Guid _platform = Guid.CreateVersion7();
    private readonly FakeSessions _sessions = new();
    private readonly HashSet<Guid> _platformOwners = [];

    private sealed class FakeSessions : ISessionService
    {
        public Dictionary<string, SessionInfo> ByToken { get; } = [];

        public Task<SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken cancellationToken) =>
            Task.FromResult(token is not null && ByToken.TryGetValue(token, out var session) ? session : null);

        public Task<CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecoveryWorld(OwnerInvitationEndToEndTests test) : IPlatformCaller, IPlatformAdminRoleSource, IOwnerRecoveryParties
    {
        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(test._actor.Actor.Type == "platform_admin");

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken ct) =>
            Task.FromResult<string?>(organizationId != test._platform ? null : test._platformOwners.Contains(userRef) ? "platform-owner" : "platform-admin");

        public Task<Guid?> PlatformOrganizationIdAsync(CancellationToken ct) => Task.FromResult<Guid?>(test._platform);

        public Task<bool> OrganizationExistsAsync(Guid organizationId, CancellationToken ct) => Task.FromResult(true);
    }

    private void AddRecoveryFakes(IServiceCollection services)
    {
        var world = new RecoveryWorld(this);
        services.Replace(ServiceDescriptor.Singleton<IOwnerRecoveryParties>(world));
        services.AddSingleton<IPlatformCaller>(world);
        services.AddSingleton<IPlatformAdminRoleSource>(world);
        services.AddSingleton<ISessionService>(_sessions);
        services.AddSingleton<OwnerRecoveryExpiryJob>(); // the job alone: tests run it themselves
    }

    private sealed record Recovering(Guid Organization, string Host, string FirstOwner, Guid Recovery);

    /// <summary>An Active organization with one accepted owner, and a twice-approved recovery to <paramref name="claimant"/> that is still in its waiting period.</summary>
    private async Task<Recovering> ApprovedRecoveryAsync(string claimant, Func<Guid, Task>? beforeRequest = null)
    {
        var first = NewAddress();
        var (organization, host) = await CreateAsync(first);
        await ActivateAsync(organization);
        Assert.Contains(Success, await AcceptAsync(host, Assert.Single(await TokensAsync(organization, first))), StringComparison.Ordinal);
        if (beforeRequest is not null)
        {
            await beforeRequest(organization);
        }

        var owner = Guid.CreateVersion7();
        _platformOwners.Add(owner);
        _actor.Actor = new EventActor("platform_admin", Guid.CreateVersion7());
        var requested = await SendInAsync(_platform, new RequestOwnerRecoveryCommand(organization, claimant, "owner left", "T-1"));
        Assert.True(requested.IsSuccess, requested.IsFailure ? requested.Error.Code : null);
        foreach (var approver in new[] { Guid.CreateVersion7(), owner })
        {
            _actor.Actor = new EventActor("platform_admin", approver);
            var approved = await SendInAsync(_platform, new ApproveOwnerRecoveryCommand(organization, requested.Value.Id));
            Assert.True(approved.IsSuccess, approved.IsFailure ? approved.Error.Code : null);
        }

        _actor.Actor = new EventActor("system", null);
        await DispatchAsync();
        return new Recovering(organization, host, first, requested.Value.Id);
    }

    private async Task<Synvro.BuildingBlocks.Domain.Result<T>> SendInAsync<T>(Guid context, Synvro.BuildingBlocks.Application.Commands.ICommand<T> command)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>()
            .Set(new Ctx(new OrganizationId(context), "x", new Uri("https://x.auth.localhost/")));
        return await scope.ServiceProvider.GetRequiredService<Synvro.BuildingBlocks.Application.Commands.ICommandBus>().SendAsync(command);
    }

    private async Task LetPassAsync(Guid organization, string interval) =>
        await ScalarAsync($"WITH u AS (UPDATE organizations.owner_recoveries SET requested_at = requested_at - interval '{interval}', approved_at = approved_at - interval '{interval}' WHERE organization_id = @o RETURNING 1) SELECT count(*) FROM u", ("o", organization));

    /// <summary>One run of the Worker's job, then what it published is delivered.</summary>
    private async Task RunJobAsync()
    {
        _actor.Actor = new EventActor("system", null);
        await _host.Services.GetRequiredService<OwnerRecoveryExpiryJob>().RunAsync(default);
        await DispatchAsync();
    }

    /// <summary>Lets the waiting period pass, sends the invitation and returns the mails the claimant got for it.</summary>
    private async Task<List<string>> InviteAsync(Recovering recovering, string claimant)
    {
        await LetPassAsync(recovering.Organization, "72 hours 1 minute");
        var before = await MailsAsync(recovering.Organization, claimant);
        await RunJobAsync();
        return [.. (await MailsAsync(recovering.Organization, claimant)).Skip(before.Count)];
    }

    private async Task<List<string>> MailsAsync(Guid organization, string address)
    {
        await TokensAsync(organization, address); // delivers what is queued
        return [.. _channel.Sent.Where(m => m.Recipient == address).Select(m => m.BodyHtml)];
    }

    private static string TokenOf(string mail) => TokenInLink().Match(mail).Groups[1].Value;

    private Task<string> RecoveryStatusAsync(Guid organization) =>
        ScalarAsync("SELECT coalesce(string_agg(status || ':' || (email IS NULL)::text, ','), '') FROM organizations.owner_recoveries WHERE organization_id = @o", ("o", organization));

    private async Task<Guid> UserIdAsync(Guid organization, string address) =>
        Guid.Parse(await ScalarAsync("SELECT id::text FROM users.users WHERE organization_id = @o AND username = @u", ("o", organization), ("u", address)));

    private Task<string> OwnersAsync(Guid organization) =>
        ScalarAsync("SELECT coalesce(string_agg(u.username, ',' ORDER BY u.username), '') FROM authz.role_assignments a JOIN users.users u ON u.id = a.subject_id AND u.organization_id = a.organization_id WHERE a.organization_id = @o AND a.role_ref = 'organization-owner'", ("o", organization));

    private static string Both(params string[] addresses) => string.Join(',', addresses.Order(StringComparer.Ordinal));

    /// <summary>A user who is already in the organization, with this address as their only one.</summary>
    private async Task AddUserAsync(Guid organization, string address, string status, bool verified = true) =>
        await ScalarAsync(
            "WITH u AS (INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @o, @a, @s) RETURNING id), "
            + "e AS (INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) SELECT @eid, @o, id, @a, @a, true, CASE WHEN @v THEN now() END FROM u RETURNING 1) SELECT count(*) FROM e",
            ("id", Guid.CreateVersion7()), ("eid", Guid.CreateVersion7()), ("o", organization), ("a", address), ("s", status), ("v", verified));

    /// <summary>The confirmation page for an account that signs in: GET, then (when it offers the form) the POST.</summary>
    private async Task<(HttpStatusCode Status, string? Location, string Body)> ConfirmAsync(string host, string token, string? session)
    {
        using var client = new HttpClient(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri("https://" + host) };
        using var get = new HttpRequestMessage(HttpMethod.Get, "/auth/accept-owner-recovery?token=" + token);
        if (session is not null)
        {
            get.Headers.Add("Cookie", $"{SessionCookies.Name}={session}");
        }

        var page = await client.SendAsync(get);
        var body = await page.Content.ReadAsStringAsync();
        var csrf = CsrfField().Match(body);
        if (!csrf.Success)
        {
            return (page.StatusCode, page.Headers.Location?.ToString(), body);
        }

        using var post = new HttpRequestMessage(HttpMethod.Post, "/auth/accept-owner-recovery") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf.Groups[1].Value, ["token"] = token }) };
        post.Headers.Add("Cookie", $"{SessionCookies.Name}={session}; {page.Headers.GetValues("Set-Cookie").First().Split(';')[0]}");
        var done = await client.SendAsync(post);
        return (done.StatusCode, done.Headers.Location?.ToString(), await done.Content.ReadAsStringAsync());
    }

    private string SignIn(Guid user, TimeSpan? ago = null)
    {
        var token = "s-" + Guid.NewGuid().ToString("N");
        _sessions.ByToken[token] = new SessionInfo(Guid.CreateVersion7(), user, DateTimeOffset.UtcNow - (ago ?? TimeSpan.Zero), ["pwd"]);
        return token;
    }

    private Task<string> TrailAsync(Guid chain) =>
        ScalarAsync("SELECT coalesce(string_agg(action, ',' ORDER BY seq), '') FROM audit.audit_events WHERE scope_key = @s AND action LIKE 'organization.owner_recovery.%'", ("s", chain.ToString()));

    private const string FullTrail =
        "organization.owner_recovery.request,organization.owner_recovery.approve,organization.owner_recovery.approve,organization.owner_recovery.invite,organization.owner_recovery.accept";

    [Fact]
    [Trait("FR", "FR-RLM-009")]
    [Trait("AS", "AS-RLM-23")]
    [Trait("AS", "AS-RLM-26")]
    [Trait("AS", "AS-RLM-27")]
    public async Task Nothing_is_sent_before_72_hours_then_one_invitation_and_a_notice_to_the_owners_and_accepting_it_makes_the_new_user_an_owner()
    {
        var claimant = NewAddress();
        var r = await ApprovedRecoveryAsync(claimant);
        var noticesBefore = (await MailsAsync(r.Organization, r.FirstOwner)).Count;

        await LetPassAsync(r.Organization, "71 hours 59 minutes");
        await RunJobAsync();
        Assert.Equal("Waiting:false", await RecoveryStatusAsync(r.Organization));
        Assert.Empty(await MailsAsync(r.Organization, claimant));
        Assert.Equal("none", await UserStatusAsync(r.Organization, claimant));

        await LetPassAsync(r.Organization, "2 minutes");
        await RunJobAsync();
        await RunJobAsync(); // once only

        Assert.Equal("Invited:false", await RecoveryStatusAsync(r.Organization));
        var mail = Assert.Single(await MailsAsync(r.Organization, claimant));
        Assert.Contains("/auth/accept-invitation?token=", mail, StringComparison.Ordinal);
        var notices = await MailsAsync(r.Organization, r.FirstOwner);
        Assert.Equal(noticesBefore + 1, notices.Count);
        Assert.DoesNotContain(claimant, notices[^1], StringComparison.Ordinal);
        Assert.DoesNotContain("token=", notices[^1], StringComparison.Ordinal);
        Assert.Equal(r.FirstOwner, await OwnersAsync(r.Organization)); // nothing before acceptance

        Assert.Contains(Success, await AcceptAsync(r.Host, TokenOf(mail)), StringComparison.Ordinal);

        Assert.Equal(Both(r.FirstOwner, claimant), await OwnersAsync(r.Organization)); // the earlier owner is untouched
        Assert.Equal("Active", await UserStatusAsync(r.Organization, r.FirstOwner));
        Assert.Equal("Accepted:true", await RecoveryStatusAsync(r.Organization));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM authz.role_assignments a JOIN users.users u ON u.id = a.subject_id WHERE u.username = @u", ("u", claimant)));
        Assert.Equal(FullTrail, await TrailAsync(r.Organization));
        Assert.EndsWith(FullTrail, await TrailAsync(_platform), StringComparison.Ordinal);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE payload::text ILIKE '%' || @a || '%'", ("a", claimant)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE data_jsonb::text ILIKE '%' || @a || '%'", ("a", claimant)));
        Assert.Contains(Invalid, await AcceptAsync(r.Host, TokenOf(mail)), StringComparison.Ordinal); // single use
    }

    [Theory]
    [Trait("FR", "FR-RLM-009")]
    [Trait("AS", "AS-RLM-24")]
    [InlineData("Cancelled")]
    [InlineData("Expired")]
    public async Task A_cancelled_or_expired_recovery_leaves_a_sent_link_dead(string end)
    {
        var claimant = NewAddress();
        var r = await ApprovedRecoveryAsync(claimant);
        var token = TokenOf(Assert.Single(await InviteAsync(r, claimant)));

        if (end == "Cancelled")
        {
            _actor.Actor = new EventActor("user", await UserIdAsync(r.Organization, r.FirstOwner));
            var cancelled = await SendInAsync(r.Organization, new CancelOwnerRecoveryCommand(r.Recovery));
            Assert.True(cancelled.IsSuccess, cancelled.IsFailure ? cancelled.Error.Code : null);
        }
        else
        {
            // The recovery's own time ends; the token is left as it was, so that the recovery alone refuses it.
            await ScalarAsync("WITH u AS (UPDATE organizations.owner_recoveries SET invitation_expires_at = now() - interval '1 second' WHERE organization_id = @o RETURNING 1) SELECT count(*) FROM u", ("o", r.Organization));
        }

        Assert.Contains(Invalid, await AcceptAsync(r.Host, token), StringComparison.Ordinal);
        Assert.Equal(r.FirstOwner, await OwnersAsync(r.Organization));
        Assert.Equal("Pending", await UserStatusAsync(r.Organization, claimant));
    }

    [Fact]
    [Trait("FR", "FR-RLM-009")]
    [Trait("AS", "AS-RLM-29")]
    public async Task An_Active_account_becomes_owner_only_after_signing_in_through_the_link_and_confirming()
    {
        var claimant = NewAddress();
        var r = await ApprovedRecoveryAsync(claimant, o => AddUserAsync(o, claimant, "Active", verified: false));
        var user = await UserIdAsync(r.Organization, claimant);
        var mail = Assert.Single(await InviteAsync(r, claimant));
        Assert.Contains("/auth/accept-owner-recovery?token=", mail, StringComparison.Ordinal);
        var token = TokenOf(mail);

        // The password page is not for this link: it cannot set a password on an account that has one.
        Assert.Contains(Invalid, await AcceptAsync(r.Host, token), StringComparison.Ordinal);
        Assert.Equal(r.FirstOwner, await OwnersAsync(r.Organization));

        // No session, and a session from before the link was sent: both must sign in, and come back here.
        foreach (var session in new[] { null, SignIn(user, TimeSpan.FromHours(1)) })
        {
            var asked = await ConfirmAsync(r.Host, token, session);
            Assert.Equal(HttpStatusCode.Redirect, asked.Status);
            Assert.Equal("/auth/login?return_url=" + Uri.EscapeDataString("/auth/accept-owner-recovery?token=" + token), asked.Location);
        }

        var someoneElse = await ConfirmAsync(r.Host, token, SignIn(await UserIdAsync(r.Organization, r.FirstOwner)));
        Assert.Contains(OtherAccount, someoneElse.Body, StringComparison.Ordinal);
        Assert.Equal(r.FirstOwner, await OwnersAsync(r.Organization));

        var done = await ConfirmAsync(r.Host, token, SignIn(user));
        Assert.Contains(Accepted, done.Body, StringComparison.Ordinal);

        Assert.Equal(Both(r.FirstOwner, claimant), await OwnersAsync(r.Organization));
        Assert.Equal("Accepted:true", await RecoveryStatusAsync(r.Organization));
        Assert.Equal("true", await ScalarAsync("SELECT (verified_at IS NOT NULL)::text FROM users.user_emails WHERE user_id = @u", ("u", user))); // the link proved the mailbox
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.password_credentials WHERE user_id = @u", ("u", user))); // no password was set
        Assert.Equal(FullTrail, await TrailAsync(r.Organization));
        Assert.Contains(Invalid, (await ConfirmAsync(r.Host, token, SignIn(user))).Body, StringComparison.Ordinal); // single use
    }

    [Fact]
    [Trait("FR", "FR-RLM-009")]
    [Trait("AS", "AS-RLM-29")]
    public async Task A_cancelled_recovery_refuses_the_confirmation_of_a_signed_in_account()
    {
        var claimant = NewAddress();
        var r = await ApprovedRecoveryAsync(claimant, o => AddUserAsync(o, claimant, "Active"));
        var token = TokenOf(Assert.Single(await InviteAsync(r, claimant)));
        _actor.Actor = new EventActor("user", await UserIdAsync(r.Organization, r.FirstOwner));
        Assert.True((await SendInAsync(r.Organization, new CancelOwnerRecoveryCommand(r.Recovery))).IsSuccess);

        var done = await ConfirmAsync(r.Host, token, SignIn(await UserIdAsync(r.Organization, claimant)));

        Assert.Contains(Invalid, done.Body, StringComparison.Ordinal);
        Assert.Equal(r.FirstOwner, await OwnersAsync(r.Organization));
    }

    [Theory]
    [Trait("FR", "FR-RLM-009")]
    [Trait("AS", "AS-RLM-28")]
    [Trait("AS", "AS-RLM-30")]
    [InlineData("Suspended")]
    [InlineData("Inactive")]
    [InlineData("Locked")]
    [InlineData("Archived")]
    public async Task Any_other_account_is_left_as_it_is_its_holder_is_told_why_and_the_platform_sees_no_difference(string status)
    {
        var claimant = NewAddress();
        var r = await ApprovedRecoveryAsync(claimant, o => AddUserAsync(o, claimant, status));

        var mail = Assert.Single(await InviteAsync(r, claimant));

        Assert.DoesNotContain("token=", mail, StringComparison.Ordinal);
        Assert.Contains("not active", mail, StringComparison.Ordinal);
        Assert.Equal(status, await UserStatusAsync(r.Organization, claimant));
        Assert.Equal(r.FirstOwner, await OwnersAsync(r.Organization));
        // What the platform can read of it is what it reads of any invited recovery.
        Assert.Equal("Invited:false", await RecoveryStatusAsync(r.Organization));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.invitation_tokens t JOIN users.users u ON u.id = t.user_id WHERE u.organization_id = @o AND u.username = @u", ("o", r.Organization), ("u", claimant)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE payload::text ILIKE '%' || @a || '%'", ("a", claimant)));
    }

    [Fact]
    [Trait("FR", "FR-RLM-009")]
    [Trait("AS", "AS-RLM-26")]
    public async Task An_invitation_of_the_organizations_own_administrator_neither_ends_nor_replaces_the_recovery_link()
    {
        var claimant = NewAddress();
        var r = await ApprovedRecoveryAsync(claimant);
        var token = TokenOf(Assert.Single(await InviteAsync(r, claimant)));
        var user = await UserIdAsync(r.Organization, claimant);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var port = scope.ServiceProvider.GetRequiredService<Synvro.Modules.UsersCredentials.Contracts.IInvitationPort>();
            Assert.True((await port.SendAsync(r.Organization, new Uri($"https://{r.Host}/"), user, "user", Guid.CreateVersion7(), default)).IsSuccess);
            Assert.True((await port.RevokeAsync(r.Organization, user, "user", Guid.CreateVersion7(), default)).IsSuccess);
        }

        Assert.Contains(Success, await AcceptAsync(r.Host, token), StringComparison.Ordinal);
        Assert.Equal(Both(r.FirstOwner, claimant), await OwnersAsync(r.Organization));
    }
}
