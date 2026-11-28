using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>What a password lock publishes, and the one email a day per type of lock, on a real database (FR-USR-004; owner decision 2026-11-27).</summary>
public partial class LoginIntegrationTests
{
    private Task<string> LockEventsAsync(Guid org) => ScalarAsync(
        "SELECT coalesce(string_agg((payload->'data'->>'UserId') || ' ' || (payload->'data'->>'Lock'), ',' ORDER BY created_at, id), '') FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.locked'",
        ("o", org));

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-27")]
    public async Task Starting_the_accounts_lock_publishes_one_event_with_ids_and_the_type_only()
    {
        var (org, username, id) = await SeedAsync("rae");

        await FailAsync(org, username, browser: null, times: 4);
        Assert.Equal("", await LockEventsAsync(org));

        await FailAsync(org, username, browser: null, times: 1);
        // Refused while locked: no further lock starts.
        await FailAsync(org, username, browser: null, times: 3);

        Assert.Equal($"{id} account_password", await LockEventsAsync(org));
        var payload = await ScalarAsync("SELECT payload::text FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.locked'", ("o", org));
        Assert.DoesNotContain(username, payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(WrongPassword, payload, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-27")]
    public async Task Starting_a_known_browsers_lock_publishes_an_event_of_its_own_type()
    {
        var (org, username, id) = await SeedAsync("sam");
        var mine = await Browsers().RememberAsync(org, id, null, default);

        await FailAsync(org, username, mine, times: 4);
        Assert.Equal("", await LockEventsAsync(org));
        await FailAsync(org, username, mine, times: 2);

        Assert.Equal($"{id} known_browser_password", await LockEventsAsync(org));
    }

    private sealed class Sender : INotificationSender
    {
        public ConcurrentBag<NotificationRequest> Sent { get; } = [];

        public Task<bool> EnqueueAsync(NotificationRequest request, CancellationToken cancellationToken)
        {
            Sent.Add(request);
            return Task.FromResult(true);
        }
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-27")]
    public async Task Real_password_and_second_step_locks_pass_the_dispatcher_and_each_queues_an_email()
    {
        var (org, username, id) = await SeedAsync("wyn");
        await FailAsync(org, username, browser: null);
        var totp = new PostgresTotpStore(pg.App);
        Assert.True(await totp.UpsertPendingAsync(org, id, [1, 2, 3], default));
        await totp.LockAsync(org, (await totp.FindAsync(org, id, default))!.Id, DateTimeOffset.UtcNow.AddMinutes(15), default);
        var sender = new Sender();
        var services = new ServiceCollection();
        services.AddSingleton<IUserContactStore>(new PostgresUserContactStore(pg.App));
        services.AddSingleton<ILockoutNoticeStore>(new PostgresLockoutNoticeStore(pg.App));
        services.AddSingleton<INotificationSender>(sender);
        services.AddScoped<IIntegrationEventConsumer, PasswordLockNoticeConsumer>();
        services.AddScoped<IIntegrationEventConsumer, SecondStepLockNoticeConsumer>();
        var dispatcher = new OutboxDispatcher(pg.App, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);

        // The database is shared with other tests, so their lock events are dispatched too.
        while ((await dispatcher.RunOnceAsync(100, default)).Dispatched > 0)
        {
        }

        var mine = sender.Sent.Where(s => s.OrganizationId == org).Select(s => s.Variables["event"]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, mine.Count);
        Assert.Contains("wrong codes", mine[0], StringComparison.Ordinal);
        Assert.Contains("wrong passwords", mine[1], StringComparison.Ordinal);
        Assert.All(sender.Sent.Where(s => s.OrganizationId == org), s => Assert.Equal($"{username}@mail.example", s.Recipient));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type IN ('user.locked', 'mfa.locked') AND state <> 'Dispatched'", ("o", org)));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-27")]
    public void The_users_module_registers_both_lockout_emails()
    {
        var registered = new ServiceCollection().AddUsersModule(new BreachedPasswordOptions(null)).Where(d => d.ServiceType == typeof(IIntegrationEventConsumer)).Select(d => d.ImplementationType).ToList();

        Assert.Contains(typeof(PasswordLockNoticeConsumer), registered);
        Assert.Contains(typeof(SecondStepLockNoticeConsumer), registered);
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-28")]
    public async Task One_notice_a_day_for_each_type_of_lock_and_the_same_lock_may_be_handled_again()
    {
        var (org, _, id) = await SeedAsync("tea");
        var store = new PostgresLockoutNoticeStore(pg.App);
        var first = Guid.CreateVersion7();
        var start = DateTimeOffset.UtcNow.AddDays(-3);
        Task<bool> Claim(Guid lockEvent, TimeSpan after, string type = "account_password") => store.ClaimAsync(org, id, type, lockEvent, start + after, default);

        Assert.True(await Claim(first, TimeSpan.Zero));
        // Its handling is repeated after a failure.
        Assert.True(await Claim(first, TimeSpan.Zero));
        Assert.False(await Claim(Guid.CreateVersion7(), TimeSpan.FromMinutes(15)));
        Assert.False(await Claim(Guid.CreateVersion7(), TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1)));
        // Another type is told separately.
        Assert.True(await Claim(Guid.CreateVersion7(), TimeSpan.FromMinutes(15), "second_step"));
        Assert.True(await Claim(Guid.CreateVersion7(), TimeSpan.FromMinutes(15), "known_browser_password"));
        // A day after the last lock that was told, not after the last lock.
        Assert.True(await Claim(Guid.CreateVersion7(), TimeSpan.FromHours(24)));
        Assert.False(await Claim(Guid.CreateVersion7(), TimeSpan.FromHours(47)));
        // An older lock handled late is not news.
        Assert.False(await Claim(first, TimeSpan.Zero));
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("AS", "AS-USR-28")]
    public async Task Of_locks_handled_at_the_same_moment_one_is_told()
    {
        var (org, _, id) = await SeedAsync("uma");
        var store = new PostgresLockoutNoticeStore(pg.App);
        var at = DateTimeOffset.UtcNow;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.ClaimAsync(org, id, "account_password", Guid.CreateVersion7(), at, default)));

        Assert.Single(results, r => r);
    }

    [Fact]
    [Trait("FR", "FR-USR-004")]
    [Trait("Category", "Isolation")]
    public async Task One_organization_cannot_see_or_use_up_anothers_notices()
    {
        var (org, _, id) = await SeedAsync("vic");
        var store = new PostgresLockoutNoticeStore(pg.App);
        var at = DateTimeOffset.UtcNow;
        Assert.True(await store.ClaimAsync(org, id, "account_password", Guid.CreateVersion7(), at, default));

        // From another organization the row can be neither changed nor replaced: the database refuses.
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => store.ClaimAsync(Guid.CreateVersion7(), id, "account_password", Guid.CreateVersion7(), at.AddDays(2), default));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM users.lockout_notices WHERE user_id = @id AND organization_id = @o", ("id", id), ("o", org)));
    }
}
