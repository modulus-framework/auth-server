using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The production <see cref="IIdempotencyStore"/>: one row per organization and key in <c>core.idempotency_keys</c>, saved inside the command's unit of work so the record and the change commit
/// or roll back together. The lookup runs in that unit of work too, behind a lock on the key. Without an organization context it fails closed. The response type is
/// stored by name and only types of <c>Synvro.*</c> assemblies are read back.
/// </summary>
public sealed class PostgresIdempotencyStore(IDbSession session, IOrganizationContextAccessor context) : IIdempotencyStore
{
    private Guid Organization => (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;

    public async Task<IdempotencyRecord?> ClaimAsync(string key, CancellationToken cancellationToken)
    {
        var organization = Organization;

        // Held until the transaction ends. Read committed: the statement after the wait sees what the holder committed.
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('idempotency:' || @o || ':' || @k, 0))", session.Connection, session.Transaction))
        {
            hold.Parameters.AddWithValue("o", organization.ToString());
            hold.Parameters.AddWithValue("k", key);
            await hold.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand(
            "SELECT request_hash, response_type, response::text FROM core.idempotency_keys WHERE organization_id = @o AND key = @k AND created_at > now() - @window",
            session.Connection,
            session.Transaction);
        query.Parameters.AddWithValue("o", organization);
        query.Parameters.AddWithValue("k", key);
        query.Parameters.AddWithValue("window", IdempotencyLimits.Window);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var typeName = reader.GetString(1);
        var type = typeName.StartsWith("Synvro.", StringComparison.Ordinal) ? Type.GetType(typeName, throwOnError: false) : null;
        var response = type is null ? null : JsonSerializer.Deserialize(reader.GetString(2), type, JsonSerializerOptions.Web);
        return response is null ? throw new InvalidOperationException("The stored idempotent response cannot be read back.") : new IdempotencyRecord(reader.GetString(0), response);
    }

    public async Task SaveAsync(string key, IdempotencyRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var insert = new NpgsqlCommand(
            // A row that is still there is one past its window, which the new request takes over.
            "INSERT INTO core.idempotency_keys (organization_id, key, request_hash, response_type, response) VALUES (@o, @k, @h, @t, @r::jsonb) " +
            "ON CONFLICT (organization_id, key) DO UPDATE SET request_hash = excluded.request_hash, response_type = excluded.response_type, response = excluded.response, created_at = excluded.created_at",
            session.Connection,
            session.Transaction);
        insert.Parameters.AddWithValue("o", Organization);
        insert.Parameters.AddWithValue("k", key);
        insert.Parameters.AddWithValue("h", record.RequestHash);
        insert.Parameters.AddWithValue("t", record.Response.GetType().AssemblyQualifiedName ?? record.Response.GetType().FullName ?? string.Empty);
        insert.Parameters.AddWithValue("r", JsonSerializer.Serialize(record.Response, record.Response.GetType(), JsonSerializerOptions.Web));
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
