using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.ManagementApi.Contracts;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary>A delivery the Worker has taken to send. <see cref="Attempts"/> counts this one and identifies the claim.</summary>
public sealed record ClaimedWebhookDelivery(Guid Id, Guid WebhookId, Guid EventId, string Url, string SecretRef, byte[] Body, int Attempts);

/// <summary>The data of <c>webhook.delivery_failed</c>: ids only.</summary>
public sealed record WebhookDeliveryFailed(Guid WebhookId, Guid DeliveryId, Guid EventId);

/// <summary>
/// The delivery queue outside any command (the fan-out consumer in the web host, the sender in the Worker). Each call runs its own transaction as <c>synvro_app</c> with
/// <c>app.organization_id</c> set, so row-level security confines it to one organization.
/// </summary>
public sealed class PostgresWebhookSendStore(NpgsqlDataSource dataSource)
{
    /// <summary>How long the body of a delivery is kept, for retries and replay.</summary>
    public static readonly TimeSpan PayloadKept = TimeSpan.FromDays(30);

    private const string Open = "status IN ('Queued', 'Failed')";

    /// <summary>One delivery of the event for every enabled webhook of the organization that subscribes to it; a repeat adds nothing, nor does an organization being erased.</summary>
    public async Task EnqueueAsync(Guid organizationId, Guid eventId, string eventType, string payload, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await InOrganizationAsync(organizationId, async (connection, transaction) =>
        {
            var webhooks = new List<Guid>();
            await using (var find = new NpgsqlCommand(
                "SELECT id FROM api.webhooks WHERE enabled AND @type = ANY(subscribed_events) AND NOT organizations.erasure_started(organization_id)", connection, transaction))
            {
                find.Parameters.AddWithValue("type", eventType);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    webhooks.Add(reader.GetGuid(0));
                }
            }

            foreach (var webhook in webhooks)
            {
                await using var add = new NpgsqlCommand(
                    "INSERT INTO api.webhook_deliveries (id, organization_id, webhook_id, event_id, event_type, payload, status, next_attempt_at, created_at) " +
                    "VALUES (@id, @o, @w, @e, @type, @payload, 'Queued', @now, @now) ON CONFLICT (organization_id, webhook_id, event_id) DO NOTHING", connection, transaction);
                add.Parameters.AddWithValue("id", Guid.CreateVersion7());
                add.Parameters.AddWithValue("o", organizationId);
                add.Parameters.AddWithValue("w", webhook);
                add.Parameters.AddWithValue("e", eventId);
                add.Parameters.AddWithValue("type", eventType);
                add.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = payload });
                add.Parameters.AddWithValue("now", now.ToUniversalTime());
                await add.ExecuteNonQueryAsync(cancellationToken);
            }

            return 0;
        }, cancellationToken);
    }

    /// <summary>
    /// Takes the due deliveries of enabled webhooks, counting the attempt now, and holds them for <paramref name="lease"/>. Before that: bodies past their time are cleared, and what can no longer
    /// be sent (no body, or a last attempt whose sender never reported) is dead-lettered.
    /// </summary>
    public Task<IReadOnlyList<ClaimedWebhookDelivery>> ClaimAsync(Guid organizationId, DateTimeOffset now, TimeSpan lease, int batch, int maxAttempts, CancellationToken cancellationToken) =>
        InOrganizationAsync<IReadOnlyList<ClaimedWebhookDelivery>>(organizationId, async (connection, transaction) =>
        {
            await using (var clear = new NpgsqlCommand(
                $"UPDATE api.webhook_deliveries SET payload = NULL, status = CASE WHEN {Open} THEN 'DeadLettered' ELSE status END WHERE payload IS NOT NULL AND created_at < @before", connection, transaction))
            {
                clear.Parameters.AddWithValue("before", (now - PayloadKept).ToUniversalTime());
                await clear.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var abandoned = new NpgsqlCommand(
                $"UPDATE api.webhook_deliveries SET status = 'DeadLettered', last_error = coalesce(last_error, 'abandoned') WHERE {Open} AND attempts >= @max AND next_attempt_at <= @now", connection, transaction))
            {
                abandoned.Parameters.AddWithValue("max", maxAttempts);
                abandoned.Parameters.AddWithValue("now", now.ToUniversalTime());
                await abandoned.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var claim = new NpgsqlCommand(
                $"""
                WITH due AS (
                  SELECT d.id, w.url, w.secret_ref FROM api.webhook_deliveries d JOIN api.webhooks w ON w.organization_id = d.organization_id AND w.id = d.webhook_id
                  WHERE w.enabled AND d.payload IS NOT NULL AND d.{Open} AND d.attempts < @max AND d.next_attempt_at <= @now
                  ORDER BY d.next_attempt_at LIMIT @batch FOR UPDATE OF d SKIP LOCKED)
                UPDATE api.webhook_deliveries d SET attempts = d.attempts + 1, next_attempt_at = @until FROM due WHERE d.id = due.id
                RETURNING d.id, d.webhook_id, d.event_id, due.url, due.secret_ref, d.payload::text, d.attempts
                """, connection, transaction);
            claim.Parameters.AddWithValue("max", maxAttempts);
            claim.Parameters.AddWithValue("now", now.ToUniversalTime());
            claim.Parameters.AddWithValue("until", (now + lease).ToUniversalTime());
            claim.Parameters.AddWithValue("batch", batch);
            var claimed = new List<ClaimedWebhookDelivery>();
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add(new ClaimedWebhookDelivery(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
                    System.Text.Encoding.UTF8.GetBytes(reader.GetString(5)), reader.GetInt32(6)));
            }

            return claimed;
        }, cancellationToken);

    /// <summary>Records the outcome of one claim; a dead letter is published in the same transaction. A claim another sender has taken over is left alone.</summary>
    public Task CompleteAsync(Guid organizationId, ClaimedWebhookDelivery claim, string status, int? statusCode, string? error, DateTimeOffset now, DateTimeOffset? nextAttempt, CancellationToken cancellationToken) =>
        InOrganizationAsync(organizationId, async (connection, transaction) =>
        {
            await using var update = new NpgsqlCommand(
                "UPDATE api.webhook_deliveries SET status = @status, last_status_code = @code, last_error = @error, next_attempt_at = @next WHERE id = @id AND attempts = @attempts", connection, transaction);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.Add(new NpgsqlParameter("code", NpgsqlDbType.Integer) { Value = (object?)statusCode ?? DBNull.Value });
            update.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
            update.Parameters.Add(new NpgsqlParameter("next", NpgsqlDbType.TimestampTz) { Value = (object?)nextAttempt?.ToUniversalTime() ?? DBNull.Value });
            update.Parameters.AddWithValue("id", claim.Id);
            update.Parameters.AddWithValue("attempts", claim.Attempts);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 1 && status == "DeadLettered")
            {
                await new PostgresEventOutbox(new Session(connection, transaction)).EnqueueAsync(
                    new EventEnvelope(Guid.CreateVersion7(), ManagementApiEventTypes.WebhookDeliveryFailed, now, new OrganizationId(organizationId), Guid.CreateVersion7().ToString(), new EventActor("system", null),
                        new WebhookDeliveryFailed(claim.WebhookId, claim.Id, claim.EventId)),
                    cancellationToken);
            }

            return 0;
        }, cancellationToken);

    private async Task<T> InOrganizationAsync<T>(Guid organizationId, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, true)", connection, transaction))
        {
            set.Parameters.AddWithValue("o", organizationId.ToString());
            await set.ExecuteNonQueryAsync(cancellationToken);
        }

        var result = await work(connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private sealed record Session(NpgsqlConnection Connection, NpgsqlTransaction Transaction) : IDbSession
    {
        public Guid TransactionId { get; } = Guid.CreateVersion7();
    }
}
