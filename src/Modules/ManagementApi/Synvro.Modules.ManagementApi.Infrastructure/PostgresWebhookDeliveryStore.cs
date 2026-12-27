using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.ManagementApi.Application;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary>Deliveries inside the command's unit of work (row-level security limits them to the current organization).</summary>
public sealed class PostgresWebhookDeliveryStore(IDbSession session) : IWebhookDeliveryStore
{
    private const string Columns = "id, event_id, status, attempts, next_attempt_at, last_error";

    public async Task AddAsync(Guid organizationId, Guid webhookId, Guid deliveryId, WebhookEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        await using var command = Command(
            "INSERT INTO api.webhook_deliveries (id, organization_id, webhook_id, event_id, event_type, payload, status, next_attempt_at, created_at) VALUES (@id, @o, @w, @e, @type, @payload, 'Queued', @at, @at)");
        command.Parameters.AddWithValue("id", deliveryId);
        command.Parameters.AddWithValue("o", organizationId);
        command.Parameters.AddWithValue("w", webhookId);
        command.Parameters.AddWithValue("e", envelope.Id);
        command.Parameters.AddWithValue("type", envelope.Type);
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(envelope, JsonSerializerOptions.Web) });
        command.Parameters.AddWithValue("at", envelope.OccurredAt.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WebhookDeliveryDto>> ListAsync(Guid webhookId, int limit, Guid? before, CancellationToken cancellationToken)
    {
        await using var command = Command($"SELECT {Columns} FROM api.webhook_deliveries WHERE webhook_id = @w AND (@before::uuid IS NULL OR id < @before) ORDER BY id DESC LIMIT @limit");
        command.Parameters.AddWithValue("w", webhookId);
        command.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.Uuid) { Value = (object?)before ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit);
        var rows = new List<WebhookDeliveryDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    public async Task<(WebhookDeliveryDto Delivery, bool HasPayload)?> FindForReplayAsync(Guid webhookId, Guid deliveryId, CancellationToken cancellationToken)
    {
        await using var command = Command($"SELECT {Columns}, payload IS NOT NULL FROM api.webhook_deliveries WHERE webhook_id = @w AND id = @id FOR UPDATE");
        command.Parameters.AddWithValue("w", webhookId);
        command.Parameters.AddWithValue("id", deliveryId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (Read(reader), reader.GetBoolean(6)) : null;
    }

    public async Task<WebhookDeliveryDto> RequeueAsync(Guid deliveryId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            $"UPDATE api.webhook_deliveries SET status = 'Queued', attempts = 0, next_attempt_at = @now, last_error = NULL, last_status_code = NULL WHERE id = @id RETURNING {Columns}");
        command.Parameters.AddWithValue("id", deliveryId);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Read(reader);
    }

    private static WebhookDeliveryDto Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3),
        r.IsDBNull(4) || r.GetString(2) is "Delivered" or "DeadLettered" ? null : r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetString(5));

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
