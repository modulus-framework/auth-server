using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Notifications.Tests;

public class DeliveryTests
{
    private static byte[] Key(byte seed) => Enumerable.Range(0, 32).Select(i => (byte)(i + seed)).ToArray();

    [Theory]
    [Trait("FR", "FR-NTF-002")]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 30)]
    [InlineData(4, 120)]
    [InlineData(5, 120)]
    [InlineData(7, 120)]
    public void Retry_delays_are_1_5_30_minutes_then_2_hours(int attempts, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), RetrySchedule.DelayAfter(attempts));

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public void The_eighth_attempt_is_the_last() => Assert.Null(RetrySchedule.DelayAfter(8));

    [Fact]
    [Trait("FR", "FR-NTF-004")]
    public void Payloads_sealed_under_a_retired_key_still_open_after_rotation_and_new_ones_use_the_current_key()
    {
        var org = Guid.CreateVersion7();
        var old = new AesGcmPayloadSealer(new PayloadKeyRing(1, Key(1)));
        var sealedOld = old.Seal(org, Encoding.UTF8.GetBytes("hello"));

        var rotated = new AesGcmPayloadSealer(new PayloadKeyRing(2, Key(2), new Dictionary<byte, byte[]> { [1] = Key(1) }));
        Assert.Equal("hello", Encoding.UTF8.GetString(rotated.Open(org, sealedOld)));
        Assert.Equal(2, rotated.Seal(org, [1])[0]);

        var withoutRetired = new AesGcmPayloadSealer(new PayloadKeyRing(2, Key(2)));
        Assert.ThrowsAny<Exception>(() => withoutRetired.Open(org, sealedOld));
    }

    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static readonly string Good32 = Convert.ToBase64String(Key(9));
    private static readonly string Good16 = Convert.ToBase64String(new byte[16]);

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    public void Valid_secrets_load_and_retired_keys_are_read()
    {
        var secrets = NotificationsSecrets.From(Config(new() { ["Notifications:PayloadKey"] = Good32, ["Notifications:RecipientSalt"] = Good16, ["Notifications:PayloadKeyVersion"] = "3", ["Notifications:RetiredPayloadKeys:2"] = Convert.ToBase64String(Key(4)) }));
        Assert.Equal(3, secrets.Keys.CurrentVersion);
    }

    [Theory]
    [Trait("FR", "FR-NTF-001")]
    [InlineData(null, "RecipientSalt")]
    [InlineData("", "RecipientSalt")]
    [InlineData("not-base64!!", "RecipientSalt")]
    [InlineData("AAAA", "RecipientSalt")]
    public void A_missing_or_short_salt_stops_startup_without_echoing_the_value(string? salt, string name)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => NotificationsSecrets.From(Config(new() { ["Notifications:PayloadKey"] = Good32, ["Notifications:RecipientSalt"] = salt })));
        Assert.Contains(name, ex.Message, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(salt))
        {
            Assert.DoesNotContain(salt, ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [Trait("FR", "FR-NTF-001")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAAA")]
    public void A_missing_or_wrong_sized_payload_key_stops_startup(string? key) =>
        Assert.Throws<InvalidOperationException>(() => NotificationsSecrets.From(Config(new() { ["Notifications:PayloadKey"] = key, ["Notifications:RecipientSalt"] = Good16 })));

    // --- processor with fakes

    private sealed class FakeStore : IDeliveryStore
    {
        public List<ClaimedDelivery> Due { get; } = [];

        public List<(DeliveryOutcome Outcome, DateTimeOffset? Next, string? Error)> Completed { get; } = [];

        public Task<bool> TryAddAsync(Guid organizationId, Guid id, string templateKey, string locale, byte[] recipientHash, byte[] payload, string dedupeKey, DateTimeOffset now, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<IReadOnlyList<ClaimedDelivery>> ClaimDueAsync(Guid organizationId, DateTimeOffset now, TimeSpan lease, int batch, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ClaimedDelivery>>(Due);

        public Task<bool> CompleteAsync(Guid organizationId, Guid id, int attempts, DeliveryOutcome outcome, DateTimeOffset? nextAttemptAt, string? error, string templateKey, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Completed.Add((outcome, nextAttemptAt, error));
            return Task.FromResult(true);
        }
    }

    private sealed class FakeChannel(Func<OutgoingMessage, ChannelResult> result) : INotificationChannel
    {
        public List<OutgoingMessage> Sent { get; } = [];

        public Task<ChannelResult> SendAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            return Task.FromResult(result(message));
        }
    }

    private sealed class FakeRenderer(bool exists = true) : IMessageRenderer
    {
        public Task<RenderedMessage?> RenderAsync(Guid organizationId, string templateKey, string locale, IReadOnlyDictionary<string, string> variables, CancellationToken cancellationToken) =>
            Task.FromResult(exists ? new RenderedMessage("Subject", "<p>" + variables["link"] + "</p>", null) : null);
    }

    private static readonly Guid Org = Guid.CreateVersion7();

    private static (DeliveryProcessor Processor, FakeStore Store, FakeChannel Channel) Build(Func<OutgoingMessage, ChannelResult> result, int attempts = 1, bool template = true, byte[]? payload = null)
    {
        var sealer = new AesGcmPayloadSealer(new PayloadKeyRing(1, Key(1)));
        var store = new FakeStore();
        store.Due.Add(new ClaimedDelivery(Guid.CreateVersion7(), "reset", "en", payload ?? sealer.Seal(Org, JsonSerializer.SerializeToUtf8Bytes(new QueuedPayload("a@example.com", new Dictionary<string, string> { ["link"] = "L" }))), attempts));
        var channel = new FakeChannel(result);
        return (new DeliveryProcessor(store, sealer, new FakeRenderer(template), channel, TimeProvider.System, NullLogger<DeliveryProcessor>.Instance), store, channel);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    [Trait("AS", "AS-NTF-02")]
    public async Task A_successful_send_completes_as_sent_with_the_decrypted_recipient()
    {
        var (processor, store, channel) = Build(_ => ChannelResult.Success);
        var summary = await processor.RunOrganizationAsync(Org, 10, default);

        Assert.Equal(new DeliveryRunSummary(1, 0, 0), summary);
        Assert.Equal(DeliveryOutcome.Sent, store.Completed.Single().Outcome);
        Assert.Equal("a@example.com", channel.Sent.Single().Recipient);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    [Trait("AS", "AS-NTF-02")]
    public async Task A_transient_failure_is_retried_after_the_scheduled_delay()
    {
        var (processor, store, _) = Build(_ => ChannelResult.Transient("timeout"), attempts: 2);
        var before = DateTimeOffset.UtcNow;
        var summary = await processor.RunOrganizationAsync(Org, 10, default);

        Assert.Equal(1, summary.Retried);
        var done = store.Completed.Single();
        Assert.Equal(DeliveryOutcome.Retry, done.Outcome);
        Assert.InRange(done.Next!.Value - before, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5.1));
        Assert.Equal("timeout", done.Error);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task The_eighth_failure_dead_letters()
    {
        var (processor, store, _) = Build(_ => ChannelResult.Transient("smtp_451"), attempts: 8);
        Assert.Equal(1, (await processor.RunOrganizationAsync(Org, 10, default)).Dead);
        Assert.Equal(DeliveryOutcome.DeadLetter, store.Completed.Single().Outcome);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task A_permanent_failure_or_missing_template_or_unreadable_payload_dead_letters_at_once()
    {
        var (permanent, s1, _) = Build(_ => ChannelResult.PermanentFailure("smtp_550"));
        await permanent.RunOrganizationAsync(Org, 10, default);
        Assert.Equal(DeliveryOutcome.DeadLetter, s1.Completed.Single().Outcome);

        var (noTemplate, s2, c2) = Build(_ => ChannelResult.Success, template: false);
        await noTemplate.RunOrganizationAsync(Org, 10, default);
        Assert.Equal("template_missing", s2.Completed.Single().Error);
        Assert.Empty(c2.Sent);

        var (unreadable, s3, _) = Build(_ => ChannelResult.Success, payload: new byte[40]);
        await unreadable.RunOrganizationAsync(Org, 10, default);
        Assert.Equal("payload_unreadable", s3.Completed.Single().Error);
    }

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    public async Task A_provider_exception_counts_as_transient_and_its_text_is_not_recorded()
    {
        var (processor, store, _) = Build(_ => throw new InvalidOperationException("boom a@example.com"));
        await processor.RunOrganizationAsync(Org, 10, default);
        var done = store.Completed.Single();
        Assert.Equal(DeliveryOutcome.Retry, done.Outcome);
        Assert.Equal("provider_error", done.Error);
    }
}
