using System.Text;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Notifications.Tests;

public class EnqueueTests
{
    private sealed class MemoryStore : IDeliveryStore
    {
        public List<(Guid Org, byte[] Hash, byte[] Payload, string Dedupe)> Rows { get; } = [];

        public Task<bool> TryAddAsync(Guid organizationId, Guid id, string templateKey, string locale, byte[] recipientHash, byte[] payload, string dedupeKey, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (Rows.Any(r => r.Org == organizationId && r.Hash.SequenceEqual(recipientHash) && r.Dedupe == dedupeKey))
            {
                return Task.FromResult(false);
            }

            Rows.Add((organizationId, recipientHash, payload, dedupeKey));
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ClaimedDelivery>> ClaimDueAsync(Guid organizationId, DateTimeOffset now, TimeSpan lease, int batch, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> CompleteAsync(Guid organizationId, Guid id, int attempts, DeliveryOutcome outcome, DateTimeOffset? nextAttemptAt, string? error, string templateKey, DateTimeOffset now, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static readonly byte[] Key = new byte[32];
    private static readonly byte[] Salt = new byte[16];

    private static NotificationRequest Request(Guid org, string recipient = "a@example.com", string dedupe = "d1") =>
        new(org, TemplateKeys.Reset, "en", recipient, dedupe, new Dictionary<string, string> { ["link"] = "https://x/reset?t=SECRET-TOKEN" });

    [Fact]
    [Trait("FR", "FR-NTF-002")]
    [Trait("AS", "AS-NTF-03")]
    public async Task The_same_message_is_queued_once_and_email_case_does_not_matter()
    {
        var store = new MemoryStore();
        var sender = new NotificationSender(store, new AesGcmPayloadSealer(new PayloadKeyRing(1, Key)), Salt, TimeProvider.System);
        var org = Guid.CreateVersion7();

        Assert.True(await sender.EnqueueAsync(Request(org), default));
        Assert.False(await sender.EnqueueAsync(Request(org, "A@Example.com"), default));
        Assert.True(await sender.EnqueueAsync(Request(org, dedupe: "d2"), default));
        Assert.True(await sender.EnqueueAsync(Request(Guid.CreateVersion7()), default));
    }

    [Fact]
    [Trait("FR", "FR-NTF-004")]
    public async Task The_stored_payload_holds_neither_the_address_nor_the_link_in_clear_and_opens_only_for_its_organization()
    {
        var store = new MemoryStore();
        var sealer = new AesGcmPayloadSealer(new PayloadKeyRing(1, Key));
        var sender = new NotificationSender(store, sealer, Salt, TimeProvider.System);
        var org = Guid.CreateVersion7();
        await sender.EnqueueAsync(Request(org), default);

        var row = store.Rows.Single();
        var raw = Encoding.UTF8.GetString(row.Payload);
        Assert.DoesNotContain("example.com", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-TOKEN", raw, StringComparison.Ordinal);
        Assert.Contains("SECRET-TOKEN", Encoding.UTF8.GetString(sealer.Open(org, row.Payload)), StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => sealer.Open(Guid.CreateVersion7(), row.Payload));
    }
}
