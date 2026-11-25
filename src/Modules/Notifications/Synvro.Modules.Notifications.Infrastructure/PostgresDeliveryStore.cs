using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>Runs as <c>synvro_app</c> with <c>app.organization_id</c> set per transaction (RLS), so every statement is confined to one organization.</summary>
public sealed class PostgresDeliveryStore(NpgsqlDataSource dataSource) : IDeliveryStore, INotificationHistory
{
    public async Task<IReadOnlyList<NotificationHistoryEntry>> ListAsync(Guid organizationId, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, tx, organizationId, cancellationToken);
        // Explicit column list: the sealed payload and the recipient hash are never selected.
        await using var cmd = new NpgsqlCommand(
            "SELECT id, template_key, locale, status, attempts, created_at, sent_at, error FROM notify.deliveries WHERE organization_id = @org ORDER BY created_at DESC, id DESC LIMIT @limit",
            connection,
            tx);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 200));
        var list = new List<NotificationHistoryEntry>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new NotificationHistoryEntry(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetFieldValue<DateTimeOffset>(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6), r.IsDBNull(7) ? null : r.GetString(7)));
        }

        return list;
    }

    public async Task<bool> TryAddAsync(Guid organizationId, Guid id, string templateKey, string locale, byte[] recipientHash, byte[] payload, string dedupeKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, tx, organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO notify.deliveries (id, organization_id, template_key, locale, recipient_hash, payload_enc, dedupe_key, status, next_attempt_at, created_at) VALUES (@id, @org, @tpl, @loc, @hash, @payload, @dedupe, 'Queued', @now, @now) ON CONFLICT (organization_id, template_key, recipient_hash, dedupe_key) DO NOTHING",
            connection,
            tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("tpl", templateKey);
        cmd.Parameters.AddWithValue("loc", locale);
        cmd.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = recipientHash });
        cmd.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Bytea) { Value = payload });
        cmd.Parameters.AddWithValue("dedupe", dedupeKey);
        cmd.Parameters.AddWithValue("now", now);
        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return rows == 1;
    }

    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimDueAsync(Guid organizationId, DateTimeOffset now, TimeSpan lease, int batch, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, tx, organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            WITH due AS (
              SELECT id FROM notify.deliveries
              WHERE organization_id = @org AND status IN ('Queued', 'Failed') AND next_attempt_at <= @now AND payload_enc IS NOT NULL AND attempts < 8
              ORDER BY next_attempt_at LIMIT @batch FOR UPDATE SKIP LOCKED)
            UPDATE notify.deliveries d SET attempts = d.attempts + 1, next_attempt_at = @leaseEnd
            FROM due WHERE d.id = due.id
            RETURNING d.id, d.template_key, d.locale, d.payload_enc, d.attempts
            """,
            connection,
            tx);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("leaseEnd", now + lease);
        cmd.Parameters.AddWithValue("batch", batch);
        var claimed = new List<ClaimedDelivery>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add(new ClaimedDelivery(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<byte[]>(3), reader.GetInt32(4)));
            }
        }

        // Rows whose lease ran out on the last allowed attempt are not claimable again (attempts < 8 above); close them here so they do not stay Queued for ever.
        await using (var close = new NpgsqlCommand(
            "UPDATE notify.deliveries SET status = 'DeadLettered', payload_enc = NULL, next_attempt_at = NULL, error = COALESCE(error, 'attempts_exhausted') WHERE organization_id = @org AND status IN ('Queued', 'Failed') AND attempts >= 8 AND next_attempt_at <= @now",
            connection,
            tx))
        {
            close.Parameters.AddWithValue("org", organizationId);
            close.Parameters.AddWithValue("now", now);
            await close.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return claimed;
    }

    public async Task<bool> CompleteAsync(Guid organizationId, Guid id, int attempts, DeliveryOutcome outcome, DateTimeOffset? nextAttemptAt, string? error, string templateKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, tx, organizationId, cancellationToken);
        var status = outcome switch { DeliveryOutcome.Sent => "Sent", DeliveryOutcome.Retry => "Failed", _ => "DeadLettered" };
        await using var update = new NpgsqlCommand(
            "UPDATE notify.deliveries SET status = @status, next_attempt_at = @next, error = @error, sent_at = @sent, payload_enc = CASE WHEN @purge THEN NULL ELSE payload_enc END WHERE id = @id AND organization_id = @org AND attempts = @attempts AND status IN ('Queued', 'Failed')",
            connection,
            tx);
        update.Parameters.AddWithValue("status", status);
        update.Parameters.Add(new NpgsqlParameter("next", NpgsqlDbType.TimestampTz) { Value = (object?)nextAttemptAt ?? DBNull.Value });
        update.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        update.Parameters.Add(new NpgsqlParameter("sent", NpgsqlDbType.TimestampTz) { Value = outcome == DeliveryOutcome.Sent ? now : DBNull.Value });
        update.Parameters.AddWithValue("purge", outcome != DeliveryOutcome.Retry);
        update.Parameters.AddWithValue("id", id);
        update.Parameters.AddWithValue("org", organizationId);
        update.Parameters.AddWithValue("attempts", attempts);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            return false;
        }

        // Events go into the outbox in the same transaction as the status (Constitution V); ids and codes only.
        if (outcome == DeliveryOutcome.Sent)
        {
            await AddEventAsync(connection, tx, organizationId, "notification.delivered", id, templateKey, attempts, null, now, cancellationToken);
        }
        else
        {
            await AddEventAsync(connection, tx, organizationId, "notification.failed", id, templateKey, attempts, error, now, cancellationToken);
            if (outcome == DeliveryOutcome.DeadLetter)
            {
                await AddEventAsync(connection, tx, organizationId, "notification.dead_lettered", id, templateKey, attempts, error, now, cancellationToken);
            }
        }

        await tx.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task AddEventAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid organizationId, string type, Guid deliveryId, string templateKey, int attempts, string? error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new { actor = new { Type = "system", Id = (Guid?)null }, data = new { deliveryId, templateKey, attempts, error } });
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, @type, @payload::jsonb, @cid, @at)",
            connection,
            tx);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("type", type);
        cmd.Parameters.AddWithValue("payload", payload);
        cmd.Parameters.AddWithValue("cid", $"notification-{deliveryId:N}");
        cmd.Parameters.AddWithValue("at", now);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SetOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var setup = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, tx);
        setup.Parameters.AddWithValue("org", organizationId.ToString());
        await setup.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>The keys that seal queued payloads: one current key plus retired keys kept only to open messages still in the queue (key rotation). Every key is exactly 32 bytes.</summary>
public sealed class PayloadKeyRing
{
    private readonly Dictionary<byte, byte[]> keys = [];

    public PayloadKeyRing(byte currentVersion, byte[] currentKey, IReadOnlyDictionary<byte, byte[]>? retired = null)
    {
        ArgumentNullException.ThrowIfNull(currentKey);
        if (currentVersion == 0 || currentKey.Length != 32)
        {
            throw new ArgumentException("The current payload key needs a version from 1 to 255 and exactly 32 bytes.", nameof(currentKey));
        }

        CurrentVersion = currentVersion;
        keys[currentVersion] = (byte[])currentKey.Clone();
        foreach (var (version, key) in retired ?? new Dictionary<byte, byte[]>())
        {
            if (version == 0 || key.Length != 32 || version == currentVersion)
            {
                throw new ArgumentException("Retired payload keys need a distinct version from 1 to 255 and exactly 32 bytes.", nameof(retired));
            }

            keys[version] = (byte[])key.Clone();
        }
    }

    public byte CurrentVersion { get; }

    internal byte[] Get(byte version) => keys.TryGetValue(version, out var key) ? key : throw new CryptographicException("Unknown payload key version.");
}

/// <summary>AES-256-GCM, bound to the organization and key version as associated data. Layout: version(1) | nonce(12) | tag(16) | ciphertext.</summary>
public sealed class AesGcmPayloadSealer(PayloadKeyRing ring) : IPayloadSealer
{
    private const int Header = 29;

    public byte[] Seal(Guid organizationId, byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var version = ring.CurrentVersion;
        var output = new byte[Header + plaintext.Length];
        output[0] = version;
        RandomNumberGenerator.Fill(output.AsSpan(1, 12));
        using var aes = new AesGcm(ring.Get(version), 16);
        aes.Encrypt(output.AsSpan(1, 12), plaintext, output.AsSpan(Header), output.AsSpan(13, 16), Associated(organizationId, version));
        return output;
    }

    public byte[] Open(Guid organizationId, byte[] sealedPayload)
    {
        ArgumentNullException.ThrowIfNull(sealedPayload);
        if (sealedPayload.Length < Header)
        {
            throw new CryptographicException("Sealed payload too short.");
        }

        var version = sealedPayload[0];
        var plaintext = new byte[sealedPayload.Length - Header];
        using var aes = new AesGcm(ring.Get(version), 16);
        aes.Decrypt(sealedPayload.AsSpan(1, 12), sealedPayload.AsSpan(Header), sealedPayload.AsSpan(13, 16), plaintext, Associated(organizationId, version));
        return plaintext;
    }

    private static byte[] Associated(Guid organizationId, byte version) => [.. organizationId.ToByteArray(), version];
}
