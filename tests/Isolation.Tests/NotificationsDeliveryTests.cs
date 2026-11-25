using Npgsql;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-NTF-002 on a real PostgreSQL: claiming, leases, retry, dead letter, events and isolation between organizations.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public class NotificationsDeliveryTests(PostgresFixture pg)
{
    private static readonly PayloadKeyRing Ring = new(1, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
    private static readonly byte[] Salt = new byte[16];

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Channel(Func<OutgoingMessage, ChannelResult> result) : INotificationChannel
    {
        public int Calls;

        public Task<ChannelResult> SendAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(result(message));
        }
    }

    private sealed class Renderer : IMessageRenderer
    {
        public Task<RenderedMessage?> RenderAsync(Guid organizationId, string templateKey, string locale, IReadOnlyDictionary<string, string> variables, CancellationToken cancellationToken) =>
            Task.FromResult<RenderedMessage?>(new RenderedMessage("s", "b", null));
    }

    private (PostgresDeliveryStore Store, INotificationSender Sender, DeliveryProcessor Processor, Clock Clock) Build(Channel channel)
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var store = new PostgresDeliveryStore(pg.App);
        var sealer = new AesGcmPayloadSealer(Ring);
        return (store, new NotificationSender(store, sealer, Salt, clock), new DeliveryProcessor(store, sealer, new Renderer(), channel, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<DeliveryProcessor>.Instance), clock);
    }

    private static NotificationRequest Request(Guid org, string recipient = "a@example.com") =>
        new(org, TemplateKeys.Reset, "en", recipient, "d", new Dictionary<string, string> { ["link"] = "https://x/t=SECRET" });

    private async Task<(string Status, int Attempts, bool HasPayload, string? Error)> RowAsync(Guid org)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT status, attempts, payload_enc IS NOT NULL, error FROM notify.deliveries WHERE organization_id = @o", c);
        cmd.Parameters.AddWithValue("o", org);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetString(0), r.GetInt32(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3));
    }

    private async Task<string[]> EventsAsync(Guid org)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT type FROM core.outbox_messages WHERE organization_id = @o AND type LIKE 'notification.%' ORDER BY created_at, type", c);
        cmd.Parameters.AddWithValue("o", org);
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(r.GetString(0));
        }

        return [.. list];
    }

    [Fact]
    [Trait("FR", "FR-NTF-004")]
    [Trait("AS", "AS-NTF-06")]
    public async Task History_of_a_delivered_reset_has_metadata_only_and_never_another_organizations_rows()
    {
        var (store, sender, processor, _) = Build(new Channel(_ => ChannelResult.Success));
        var org = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await sender.EnqueueAsync(Request(org), default);
        await sender.EnqueueAsync(Request(other), default);
        await processor.RunOrganizationAsync(org, 10, default);

        var history = await store.ListAsync(org, 50, default);

        var entry = Assert.Single(history);
        Assert.Equal("Sent", entry.Status);
        Assert.Equal(TemplateKeys.Reset, entry.TemplateKey);
        var text = System.Text.Json.JsonSerializer.Serialize(history);
        Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("a@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", text, StringComparison.Ordinal);
        Assert.DoesNotContain(typeof(NotificationHistoryEntry).GetProperties(), p => p.Name is "Payload" or "Recipient" or "Link" or "Token" or "Body");
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    [Trait("AS", "AS-NTF-02")]
    public async Task A_sent_message_is_marked_sent_loses_its_payload_and_publishes_delivered()
    {
        var org = Guid.CreateVersion7();
        var channel = new Channel(_ => ChannelResult.Success);
        var t = Build(channel);
        await t.Sender.EnqueueAsync(Request(org), default);

        Assert.Equal(1, (await t.Processor.RunOrganizationAsync(org, 10, default)).Sent);
        Assert.Equal(("Sent", 1, false, null), await RowAsync(org));
        Assert.Equal(["notification.delivered"], await EventsAsync(org));
        Assert.Equal(0, (await t.Processor.RunOrganizationAsync(org, 10, default)).Sent);
        Assert.Equal(1, channel.Calls);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    [Trait("AS", "AS-NTF-02")]
    public async Task Failures_back_off_then_dead_letter_on_the_eighth_attempt_with_events()
    {
        var org = Guid.CreateVersion7();
        var channel = new Channel(_ => ChannelResult.Transient("timeout"));
        var t = Build(channel);
        await t.Sender.EnqueueAsync(Request(org), default);

        Assert.Equal(1, (await t.Processor.RunOrganizationAsync(org, 10, default)).Retried);
        Assert.Equal(0, (await t.Processor.RunOrganizationAsync(org, 10, default)).Retried); // not due yet
        for (var attempt = 2; attempt <= 8; attempt++)
        {
            t.Clock.Now += TimeSpan.FromHours(3);
            await t.Processor.RunOrganizationAsync(org, 10, default);
        }

        Assert.Equal(("DeadLettered", 8, false, "timeout"), await RowAsync(org));
        Assert.Equal(8, channel.Calls);
        var events = await EventsAsync(org);
        Assert.Equal(8, events.Count(e => e == "notification.failed"));
        Assert.Single(events, e => e == "notification.dead_lettered");
        t.Clock.Now += TimeSpan.FromDays(1);
        await t.Processor.RunOrganizationAsync(org, 10, default);
        Assert.Equal(8, channel.Calls);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task Two_workers_never_take_the_same_message_and_a_lease_returns_it_after_a_crash()
    {
        var org = Guid.CreateVersion7();
        var t = Build(new Channel(_ => ChannelResult.Success));
        for (var i = 0; i < 6; i++)
        {
            await t.Sender.EnqueueAsync(Request(org, $"u{i}@example.com"), default);
        }

        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => t.Store.ClaimDueAsync(org, now, TimeSpan.FromMinutes(5), 3, default)));
        var ids = results.SelectMany(r => r).Select(c => c.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(6, ids.Count);

        Assert.Empty(await t.Store.ClaimDueAsync(org, now.AddMinutes(1), TimeSpan.FromMinutes(5), 10, default));
        var again = await t.Store.ClaimDueAsync(org, now.AddMinutes(6), TimeSpan.FromMinutes(5), 10, default);
        Assert.Equal(6, again.Count);
        Assert.All(again, c => Assert.Equal(2, c.Attempts));
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task A_result_from_a_worker_that_lost_its_lease_is_ignored()
    {
        var org = Guid.CreateVersion7();
        var t = Build(new Channel(_ => ChannelResult.Success));
        await t.Sender.EnqueueAsync(Request(org), default);
        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        var first = (await t.Store.ClaimDueAsync(org, now, TimeSpan.FromMinutes(5), 1, default)).Single();
        var second = (await t.Store.ClaimDueAsync(org, now.AddMinutes(6), TimeSpan.FromMinutes(5), 1, default)).Single();

        Assert.False(await t.Store.CompleteAsync(org, first.Id, first.Attempts, DeliveryOutcome.Sent, null, null, "reset", now, default));
        Assert.True(await t.Store.CompleteAsync(org, second.Id, second.Attempts, DeliveryOutcome.Sent, null, null, "reset", now, default));
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task One_organizations_worker_run_never_touches_another_organizations_messages()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var channel = new Channel(_ => ChannelResult.Success);
        var t = Build(channel);
        await t.Sender.EnqueueAsync(Request(a), default);
        await t.Sender.EnqueueAsync(Request(b), default);

        await t.Processor.RunOrganizationAsync(a, 10, default);
        Assert.Equal("Sent", (await RowAsync(a)).Status);
        Assert.Equal("Queued", (await RowAsync(b)).Status);
    }
}

/// <summary>FR-NTF-001: the organization's SMTP override is visible to that organization only, and only while enabled.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public class NotificationsEmailSettingsTests(PostgresFixture pg)
{
    private async Task InsertAsync(Guid org, bool enabled)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO notify.email_settings (organization_id, host, port, security, username, password_ref, from_address, enabled) VALUES (@o, 'smtp.org.test', 465, 'tls', 'u', 'bao://x#y', 'mail@org.test', @e)", c);
        cmd.Parameters.AddWithValue("o", org);
        cmd.Parameters.AddWithValue("e", enabled);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-01")]
    public async Task An_enabled_override_is_found_for_its_organization_only()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var off = Guid.CreateVersion7();
        await InsertAsync(a, true);
        await InsertAsync(off, false);
        var store = new PostgresEmailSettingsStore(pg.App);

        var found = await store.FindEnabledAsync(a, default);
        Assert.Equal(("smtp.org.test", 465, SmtpSecurity.Tls, "bao://x#y"), (found!.Host, found.Port, found.Security, found.PasswordRef));
        Assert.Null(await store.FindEnabledAsync(b, default));
        Assert.Null(await store.FindEnabledAsync(off, default));
    }
}
