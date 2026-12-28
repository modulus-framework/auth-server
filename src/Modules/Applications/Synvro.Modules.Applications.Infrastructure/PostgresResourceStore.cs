using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>
/// Resources inside the command's unit of work (<c>synvro_app</c>, RLS on <c>app.organization_id</c>). The unique indexes decide a race on an identifier or a scope: a write that loses
/// stores nothing it can keep, because the command fails and its transaction is rolled back.
/// </summary>
public sealed class PostgresResourceStore(IDbSession session) : IResourceStore
{
    public async Task<ResourceWriteOutcome> AddAsync(ApiResource resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        await using (var cmd = Command(
            "INSERT INTO apps.resources (id, organization_id, identifier, name, introspection_client_id) VALUES (@id, @org, @identifier, @name, @client) ON CONFLICT DO NOTHING"))
        {
            cmd.Parameters.AddWithValue("id", resource.Id);
            cmd.Parameters.AddWithValue("org", resource.OrganizationId);
            cmd.Parameters.AddWithValue("identifier", resource.Identifier);
            cmd.Parameters.AddWithValue("name", resource.Name);
            cmd.Parameters.Add(new NpgsqlParameter("client", NpgsqlDbType.Text) { Value = (object?)resource.IntrospectionClientId ?? DBNull.Value });
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return ResourceWriteOutcome.IdentifierTaken;
            }
        }

        return await InsertScopesAsync(resource, cancellationToken) ? ResourceWriteOutcome.Written : ResourceWriteOutcome.ScopeTaken;
    }

    public async Task<ApiResource?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        (await ReadAsync("r.id = @id", cmd => cmd.Parameters.AddWithValue("id", id), cancellationToken)).SingleOrDefault();

    public Task<IReadOnlyList<ApiResource>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken) =>
        ReadAsync("(@after::uuid IS NULL OR r.id > @after::uuid) ORDER BY r.id LIMIT @limit", cmd =>
        {
            cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
            cmd.Parameters.AddWithValue("limit", limit);
        }, cancellationToken);

    public async Task<ResourceWriteOutcome> UpdateAsync(ApiResource resource, int expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        await using (var cmd = Command(
            "UPDATE apps.resources SET name = @name, introspection_client_id = @client, updated_at = now(), row_version = row_version + 1 WHERE id = @id AND row_version = @expected"))
        {
            cmd.Parameters.AddWithValue("id", resource.Id);
            cmd.Parameters.AddWithValue("expected", expectedVersion);
            cmd.Parameters.AddWithValue("name", resource.Name);
            cmd.Parameters.Add(new NpgsqlParameter("client", NpgsqlDbType.Text) { Value = (object?)resource.IntrospectionClientId ?? DBNull.Value });
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return ResourceWriteOutcome.Stale;
            }
        }

        await DeleteScopesAsync(resource.Id, cancellationToken);
        return await InsertScopesAsync(resource, cancellationToken) ? ResourceWriteOutcome.Written : ResourceWriteOutcome.ScopeTaken;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        await DeleteScopesAsync(id, cancellationToken);
        await using var cmd = Command("DELETE FROM apps.resources WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<string>> ScopesOwnedElsewhereAsync(IReadOnlyCollection<string> scopes, Guid? except, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        await using var cmd = Command("SELECT scope_name FROM apps.resource_scopes WHERE scope_name = ANY(@scopes) AND (@except::uuid IS NULL OR resource_id <> @except::uuid)");
        cmd.Parameters.Add(new NpgsqlParameter("scopes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = scopes.ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("except", NpgsqlDbType.Uuid) { Value = (object?)except ?? DBNull.Value });
        var taken = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            taken.Add(r.GetString(0));
        }

        return taken;
    }

    public async Task<bool> IsConfidentialClientAsync(string clientId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT type FROM apps.applications WHERE client_id = @client AND status <> 'Deleted'");
        cmd.Parameters.AddWithValue("client", clientId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is string type && ApplicationTypes.TryParse(type, out var parsed) && ApplicationTypes.AllowsSecret(parsed);
    }

    private async Task<bool> InsertScopesAsync(ApiResource resource, CancellationToken cancellationToken)
    {
        if (resource.Scopes.Count == 0)
        {
            return true;
        }

        await using var cmd = Command(
            "INSERT INTO apps.resource_scopes (resource_id, organization_id, scope_name) SELECT @id, @org, s FROM unnest(@scopes) AS s ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("id", resource.Id);
        cmd.Parameters.AddWithValue("org", resource.OrganizationId);
        cmd.Parameters.Add(new NpgsqlParameter("scopes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = resource.Scopes.ToArray() });
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == resource.Scopes.Count;
    }

    private async Task DeleteScopesAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var cmd = Command("DELETE FROM apps.resource_scopes WHERE resource_id = @id");
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<ApiResource>> ReadAsync(string where, Action<NpgsqlCommand> bind, CancellationToken cancellationToken)
    {
        var rows = new List<(Guid Id, Guid Org, string Identifier, string Name, string? Client, int Version)>();
        await using (var cmd = Command($"SELECT r.id, r.organization_id, r.identifier, r.name, r.introspection_client_id, r.row_version FROM apps.resources r WHERE {where}"))
        {
            bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                rows.Add((r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5)));
            }
        }

        var list = new List<ApiResource>(rows.Count);
        foreach (var row in rows)
        {
            var scopes = new List<string>();
            await using (var cmd = Command("SELECT scope_name FROM apps.resource_scopes WHERE resource_id = @id ORDER BY scope_name"))
            {
                cmd.Parameters.AddWithValue("id", row.Id);
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await r.ReadAsync(cancellationToken))
                {
                    scopes.Add(r.GetString(0));
                }
            }

            list.Add(ApiResource.Rehydrate(row.Id, row.Org, row.Identifier, row.Name, scopes, row.Client, row.Version));
        }

        return list;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
