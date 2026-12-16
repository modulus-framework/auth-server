using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Clean-up of unconfirmed self-registrations (FR-USR-002, AS-USR-52; gap G-24, owner decision 2026-12-16: 7 days after the 24 hour link ended) on the real stack.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private Task<int> RunRegistrationCleanupAsync() => _host.Services.GetRequiredService<RegistrationCleanupJob>().RunOnceAsync(default);

    /// <summary>A self-registered user whose newest link ended <paramref name="endedDaysAgo"/> days ago (24 hours after it was sent).</summary>
    private async Task<(Guid User, string Address)> UnconfirmedAsync(double endedDaysAgo, string status = "Pending", bool verified = false, bool invited = false, bool registered = true)
    {
        var id = Guid.CreateVersion7();
        var address = $"stranger-{id:N}@mail.example";
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status, display_name) VALUES (@id, @o, @m, @s, 'Someone')", ("id", id), ("o", OrgA), ("m", address), ("s", status));
        await ExecAsync("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@e, @o, @id, @m, @m, true, CASE WHEN @v THEN now() END)", ("e", Guid.CreateVersion7()), ("o", OrgA), ("id", id), ("m", address), ("v", verified));
        if (registered)
        {
            await ExecAsync("INSERT INTO users.registration_tokens (id, organization_id, user_id, email_normalized, token_hash, created_at, expires_at) VALUES (@t, @o, @id, @m, @h, now() - (@d * interval '1 day') - interval '1 day', now() - (@d * interval '1 day'))",
                ("t", Guid.CreateVersion7()), ("o", OrgA), ("id", id), ("m", address), ("h", Guid.NewGuid().ToByteArray()), ("d", endedDaysAgo));
        }

        if (invited)
        {
            await ExecAsync("INSERT INTO users.invitation_tokens (id, organization_id, user_id, email_normalized, token_hash, created_at, expires_at) VALUES (@t, @o, @id, @m, @h, now() - interval '30 days', now() - interval '23 days')",
                ("t", Guid.CreateVersion7()), ("o", OrgA), ("id", id), ("m", address), ("h", Guid.NewGuid().ToByteArray()));
        }

        return (id, address);
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-52")]
    public async Task An_unconfirmed_registration_is_emptied_seven_days_after_its_link_ended_and_audited_without_the_address()
    {
        var (due, address) = await UnconfirmedAsync(endedDaysAgo: 7.5);

        Assert.True(await RunRegistrationCleanupAsync() >= 1);

        Assert.Equal("Deleted", await StatusOfAsync(due));
        Assert.Equal($"deleted-{due}|", await OfUserAsync("SELECT username || '|' || coalesce(display_name,'') FROM users.users WHERE organization_id = @o AND id = @u", due));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM users.user_emails WHERE organization_id = @o AND (email = @a OR email_normalized = @a)", ("o", OrgA), ("a", address)));
        Assert.Equal("0", await OfUserAsync("SELECT count(*) FROM users.registration_tokens WHERE organization_id = @o AND user_id = @u", due));
        Assert.Equal("1", await AuditedAsync("user.register.expire", due));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE type = 'audit.recorded' AND payload::text LIKE '%' || @a || '%'", ("a", address)));

        // The address is free again for a new registration, and a second run changes nothing.
        Assert.Equal(0, await RunRegistrationCleanupAsync());
        Assert.Equal("1", await AuditedAsync("user.register.expire", due));
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-52")]
    public async Task Registrations_still_inside_the_seven_days_or_with_a_live_link_are_left_alone()
    {
        var (recent, _) = await UnconfirmedAsync(endedDaysAgo: 6);
        var (live, _) = await UnconfirmedAsync(endedDaysAgo: -0.5);

        await RunRegistrationCleanupAsync();

        Assert.Equal("Pending", await StatusOfAsync(recent));
        Assert.Equal("Pending", await StatusOfAsync(live));
        Assert.Equal("1", await OfUserAsync("SELECT count(*) FROM users.registration_tokens WHERE organization_id = @o AND user_id = @u", recent));
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-52")]
    public async Task Only_a_pending_self_registration_is_touched_never_a_created_invited_verified_or_active_user()
    {
        var (created, _) = await UnconfirmedAsync(30, registered: false); // an administrator made it: no registration link
        var (invited, _) = await UnconfirmedAsync(30, invited: true);
        var (verified, _) = await UnconfirmedAsync(30, verified: true);
        var (active, _) = await UnconfirmedAsync(30, status: "Active");

        await RunRegistrationCleanupAsync();

        foreach (var (user, status) in new[] { (created, "Pending"), (invited, "Pending"), (verified, "Pending"), (active, "Active") })
        {
            Assert.Equal(status, await StatusOfAsync(user));
            Assert.Equal("0", await AuditedAsync("user.register.expire", user));
        }
    }

    [Fact]
    [Trait("FR", "FR-USR-002")]
    [Trait("AS", "AS-USR-52")]
    public async Task An_organization_under_legal_hold_keeps_its_unconfirmed_registrations()
    {
        var (due, _) = await UnconfirmedAsync(30);
        _holds.Held.Add(OrgA);
        try
        {
            await RunRegistrationCleanupAsync();
            Assert.Equal("Pending", await StatusOfAsync(due));
        }
        finally
        {
            _holds.Held.Clear();
        }

        await RunRegistrationCleanupAsync();
        Assert.Equal("Deleted", await StatusOfAsync(due));
    }
}
