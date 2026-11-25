using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>T016: the redaction canary corpus (Constitution IV) over the notification path. A reset link, a recipient address and provider error text must not surface in logs, events, history, the error column or the stored payload.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public class NotificationsRedactionTests(PostgresFixture pg)
{
    private const string Token = "CANARY-reset-token-7Q4X9ZK2";
    private const string Recipient = "canary.person@example.org";
    private const string ProviderText = "550 mailbox canary.person@example.org rejected, token CANARY-reset-token-7Q4X9ZK2";

    private static readonly PayloadKeyRing Ring = new(1, Enumerable.Range(0, 32).Select(i => (byte)(i + 7)).ToArray());

    private sealed class Capture : ILogger<DeliveryProcessor>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                text += " " + string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}"));
            }

            Lines.Add(text + (exception is null ? string.Empty : " | " + exception.GetType().FullName + ": " + exception.Message));
        }
    }

    private sealed class Channel(Func<ChannelResult> result) : INotificationChannel
    {
        public Task<ChannelResult> SendAsync(OutgoingMessage message, CancellationToken cancellationToken) => Task.FromResult(result());
    }

    private sealed class Throwing : INotificationChannel
    {
        public Task<ChannelResult> SendAsync(OutgoingMessage message, CancellationToken cancellationToken) => throw new InvalidOperationException(ProviderText);
    }

    private sealed class Renderer : IMessageRenderer
    {
        public Task<RenderedMessage?> RenderAsync(Guid organizationId, string templateKey, string locale, IReadOnlyDictionary<string, string> variables, CancellationToken cancellationToken) =>
            Task.FromResult<RenderedMessage?>(new RenderedMessage("s", variables["link"], null));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private async Task<string> DumpAsync(Guid org)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        var parts = new List<string>();
        foreach (var sql in new[]
        {
            "SELECT coalesce(string_agg(d::text, ' '), '') FROM (SELECT id, template_key, locale, status, attempts, error, encode(recipient_hash, 'escape') AS rh, encode(payload_enc, 'escape') AS pe FROM notify.deliveries WHERE organization_id = @o) d",
            "SELECT coalesce(string_agg(payload::text, ' '), '') FROM core.outbox_messages WHERE organization_id = @o",
        })
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            cmd.Parameters.AddWithValue("o", org);
            parts.Add((string)(await cmd.ExecuteScalarAsync())!);
        }

        return string.Join(' ', parts);
    }

    private async Task<(Guid Org, Capture Log, string Surfaces)> RunAsync(INotificationChannel channel, int rounds)
    {
        var org = Guid.CreateVersion7();
        var clock = new Clock();
        var store = new PostgresDeliveryStore(pg.App);
        var sealer = new AesGcmPayloadSealer(Ring);
        var log = new Capture();
        var processor = new DeliveryProcessor(store, sealer, new Renderer(), channel, clock, log);
        await new NotificationSender(store, sealer, new byte[16], clock).EnqueueAsync(new NotificationRequest(org, TemplateKeys.Reset, "en", Recipient, "d", new Dictionary<string, string> { ["link"] = "https://x/reset?t=" + Token }), default);
        for (var i = 0; i < rounds; i++)
        {
            await processor.RunOrganizationAsync(org, 10, default);
            clock.Now = clock.Now.AddHours(3);
        }

        var history = System.Text.Json.JsonSerializer.Serialize(await store.ListAsync(org, 50, default));
        return (org, log, await DumpAsync(org) + " " + history);
    }

    private static void AssertClean(string text)
    {
        Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Recipient, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("canary.person", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("FR", "FR-NTF-004")]
    [Trait("AS", "AS-NTF-06")]
    public async Task A_delivered_message_leaves_no_token_or_address_in_logs_events_history_or_rows()
    {
        var (_, log, surfaces) = await RunAsync(new Channel(() => ChannelResult.Success), 1);

        AssertClean(surfaces);
        AssertClean(string.Join('\n', log.Lines));
    }

    [Fact]
    [Trait("FR", "FR-NTF-004")]
    [Trait("AS", "AS-NTF-06")]
    public async Task Provider_error_text_with_the_token_never_reaches_logs_events_or_the_error_column()
    {
        var (_, log, surfaces) = await RunAsync(new Channel(() => ChannelResult.PermanentFailure("smtp_550")), 1);
        AssertClean(surfaces);
        AssertClean(string.Join('\n', log.Lines));

        var (_, log2, surfaces2) = await RunAsync(new Throwing(), 9);
        AssertClean(surfaces2);
        AssertClean(string.Join('\n', log2.Lines));
        Assert.Contains("DeadLettered", surfaces2, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task A_queued_message_holds_only_ciphertext()
    {
        var org = Guid.CreateVersion7();
        var clock = new Clock();
        var store = new PostgresDeliveryStore(pg.App);
        await new NotificationSender(store, new AesGcmPayloadSealer(Ring), new byte[16], clock).EnqueueAsync(new NotificationRequest(org, TemplateKeys.Reset, "en", Recipient, "d", new Dictionary<string, string> { ["link"] = "https://x/reset?t=" + Token }), default);

        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT payload_enc FROM notify.deliveries WHERE organization_id = @o", c);
        cmd.Parameters.AddWithValue("o", org);
        var raw = System.Text.Encoding.Latin1.GetString((byte[])(await cmd.ExecuteScalarAsync())!);
        Assert.DoesNotContain(Token, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("canary.person", raw, StringComparison.OrdinalIgnoreCase);
    }
}
