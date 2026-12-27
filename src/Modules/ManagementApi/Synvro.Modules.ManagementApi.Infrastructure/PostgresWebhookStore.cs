using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.ManagementApi.Application;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary>Webhooks inside the unit of work: <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security limits every read and write to the current organization.</summary>
public sealed class PostgresWebhookStore(IDbSession session) : IWebhookStore
{
    private const string Columns = "id, url, subscribed_events, secret_ref, enabled, created_at, row_version";

    public async Task AddAsync(Guid organizationId, StoredWebhook webhook, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        await using var command = Command(
            "INSERT INTO api.webhooks (id, organization_id, url, subscribed_events, secret_ref, enabled, created_at, updated_at) VALUES (@id, @o, @url, @events, @secret, @enabled, @created, @created)");
        command.Parameters.AddWithValue("o", organizationId);
        command.Parameters.AddWithValue("created", webhook.CreatedAt.ToUniversalTime());
        Bind(command, webhook);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StoredWebhook?> FindAsync(Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = Command($"SELECT {Columns} FROM api.webhooks WHERE id = @id" + (forUpdate ? " FOR UPDATE" : string.Empty));
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<StoredWebhook>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken)
    {
        await using var command = Command($"SELECT {Columns} FROM api.webhooks WHERE (@after::uuid IS NULL OR id > @after) ORDER BY id LIMIT @limit");
        command.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit);
        var rows = new List<StoredWebhook>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    public async Task<int> CountForCreateAsync(CancellationToken cancellationToken)
    {
        await using (var held = Command("SELECT pg_advisory_xact_lock(hashtextextended('api.webhooks/' || current_setting('app.organization_id'), 0))"))
        {
            await held.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = Command("SELECT count(*)::int FROM api.webhooks");
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task UpdateAsync(StoredWebhook webhook, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        await using var command = Command(
            "UPDATE api.webhooks SET url = @url, subscribed_events = @events, secret_ref = @secret, enabled = @enabled, updated_at = now(), row_version = row_version + 1 WHERE id = @id");
        Bind(command, webhook);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command("DELETE FROM api.webhooks WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Bind(NpgsqlCommand command, StoredWebhook webhook)
    {
        command.Parameters.AddWithValue("id", webhook.Id);
        command.Parameters.AddWithValue("url", webhook.Url);
        command.Parameters.Add(new NpgsqlParameter("events", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = webhook.Events.ToArray() });
        command.Parameters.AddWithValue("secret", webhook.SecretRef);
        command.Parameters.AddWithValue("enabled", webhook.Enabled);
    }

    private static StoredWebhook Read(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetFieldValue<string[]>(2), r.GetString(3), r.GetBoolean(4), r.GetFieldValue<DateTimeOffset>(5), r.GetInt32(6));

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
