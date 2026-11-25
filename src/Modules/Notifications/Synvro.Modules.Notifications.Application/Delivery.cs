using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Application;

/// <summary>Seals the variables of a queued message (recipient, links, tokens) so they are never stored in clear (FR-NTF-004). The sealed form names the key version, so keys can rotate.</summary>
public interface IPayloadSealer
{
    byte[] Seal(Guid organizationId, byte[] plaintext);

    /// <summary>Opens a payload sealed under the current or any retired key; throws when the key version is unknown or the data was altered or belongs to another organization.</summary>
    byte[] Open(Guid organizationId, byte[] sealedPayload);
}

/// <summary>A queued message taken by a worker. <c>Attempts</c> already counts this attempt.</summary>
public sealed record ClaimedDelivery(Guid Id, string TemplateKey, string Locale, byte[] Payload, int Attempts);

public enum DeliveryOutcome
{
    Sent,
    Retry,
    DeadLetter,
}

public interface IDeliveryStore
{
    /// <summary>Inserts a Queued delivery; false when (organization, template, recipient hash, dedupe key) already exists.</summary>
    Task<bool> TryAddAsync(Guid organizationId, Guid id, string templateKey, string locale, byte[] recipientHash, byte[] payload, string dedupeKey, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Takes up to <paramref name="batch"/> due deliveries of one organization with <c>FOR UPDATE SKIP LOCKED</c>, counts the attempt and leases them until <paramref name="now"/> + <paramref name="lease"/>,
    /// so concurrent workers never take the same message and a crashed worker's messages come back after the lease.
    /// </summary>
    Task<IReadOnlyList<ClaimedDelivery>> ClaimDueAsync(Guid organizationId, DateTimeOffset now, TimeSpan lease, int batch, CancellationToken cancellationToken);

    /// <summary>
    /// Records the result of the attempt in one transaction together with the integration events. Only applies when the row is still at <paramref name="attempts"/> (not re-claimed);
    /// Sent and DeadLetter purge the sealed payload. Returns false when it did not apply.
    /// </summary>
    Task<bool> CompleteAsync(Guid organizationId, Guid id, int attempts, DeliveryOutcome outcome, DateTimeOffset? nextAttemptAt, string? error, string templateKey, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Queues messages (FR-NTF-002). The recipient is stored only as a salted hash plus inside the sealed payload.</summary>
public sealed class NotificationSender(IDeliveryStore store, IPayloadSealer sealer, byte[] recipientHashSalt, TimeProvider clock) : INotificationSender
{
    public Task<bool> EnqueueAsync(NotificationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OrganizationId == Guid.Empty || string.IsNullOrWhiteSpace(request.TemplateKey) || string.IsNullOrWhiteSpace(request.Recipient) || string.IsNullOrWhiteSpace(request.DedupeKey))
        {
            throw new ArgumentException("Organization, template, recipient and dedupe key are required.", nameof(request));
        }

        var recipient = request.Recipient.Trim().ToUpperInvariant();
        var hash = HMACSHA256.HashData(recipientHashSalt, Encoding.UTF8.GetBytes(recipient));
        var payload = JsonSerializer.SerializeToUtf8Bytes(new QueuedPayload(request.Recipient.Trim(), request.Variables));
        var locale = string.IsNullOrWhiteSpace(request.Locale) ? "en" : request.Locale;
        return store.TryAddAsync(request.OrganizationId, Guid.CreateVersion7(), request.TemplateKey, locale, hash, sealer.Seal(request.OrganizationId, payload), request.DedupeKey, clock.GetUtcNow(), cancellationToken);
    }
}

/// <summary>What is sealed into <c>payload_enc</c>.</summary>
public sealed record QueuedPayload(string Recipient, IReadOnlyDictionary<string, string> Variables);
