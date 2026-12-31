using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>Registered scopes inside the command's unit of work (<c>synvro_app</c>, RLS on <c>app.organization_id</c>).</summary>
public sealed class PostgresScopeStore(IDbSession session) : IScopeStore
{
    private const string Columns = "id, organization_id, name, display_name, description, consent_required, row_version";

    public async Task<bool> AddAsync(ScopeRecord scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var cmd = Command("INSERT INTO apps.scopes (id, organization_id, name, display_name, description, consent_required) VALUES (@id, @org, @name, @display, @description, @consent) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("consent", scope.ConsentRequired);
        cmd.Parameters.AddWithValue("id", scope.Id);
        cmd.Parameters.AddWithValue("org", scope.OrganizationId);
        cmd.Parameters.AddWithValue("name", scope.Name);
        Text(cmd, "display", scope.DisplayName);
        Text(cmd, "description", scope.Description);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<ScopeRecord?> FindAsync(string name, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT {Columns} FROM apps.scopes WHERE name = @name");
        cmd.Parameters.AddWithValue("name", name);
        return (await ReadAsync(cmd, cancellationToken)).SingleOrDefault();
    }

    public async Task<IReadOnlyList<ScopeRecord>> ListAsync(int limit, string? after, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT {Columns} FROM apps.scopes WHERE (@after::text IS NULL OR name COLLATE \"C\" > @after::text) ORDER BY name COLLATE \"C\" LIMIT @limit");
        Text(cmd, "after", after);
        cmd.Parameters.AddWithValue("limit", limit);
        return await ReadAsync(cmd, cancellationToken);
    }

    public async Task<bool> UpdateAsync(ScopeRecord scope, int expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var cmd = Command("UPDATE apps.scopes SET display_name = @display, description = @description, consent_required = @consent, updated_at = now(), row_version = row_version + 1 WHERE id = @id AND row_version = @expected");
        cmd.Parameters.AddWithValue("id", scope.Id);
        cmd.Parameters.AddWithValue("expected", expectedVersion);
        cmd.Parameters.AddWithValue("consent", scope.ConsentRequired);
        Text(cmd, "display", scope.DisplayName);
        Text(cmd, "description", scope.Description);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken)
    {
        await using var cmd = Command("DELETE FROM apps.scopes WHERE name = @name");
        cmd.Parameters.AddWithValue("name", name);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> IsInUseAsync(string name, CancellationToken cancellationToken)
    {
        await using var cmd = Command(
            "SELECT EXISTS (SELECT 1 FROM apps.application_scopes s JOIN apps.applications a ON a.id = s.application_id WHERE s.scope_name = @name AND a.status <> 'Deleted') "
            + "OR EXISTS (SELECT 1 FROM apps.resource_scopes WHERE scope_name = @name)");
        cmd.Parameters.AddWithValue("name", name);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<string>> UnregisteredAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        await using var cmd = Command("SELECT name FROM apps.scopes WHERE name = ANY(@names) FOR KEY SHARE");
        cmd.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names.ToArray() });
        var found = new HashSet<string>(StringComparer.Ordinal);
        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await r.ReadAsync(cancellationToken))
            {
                found.Add(r.GetString(0));
            }
        }

        return [.. names.Where(n => !found.Contains(n))];
    }

    private static void Text(NpgsqlCommand cmd, string name, string? value) =>
        cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });

    private static async Task<IReadOnlyList<ScopeRecord>> ReadAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        var list = new List<ScopeRecord>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(ScopeRecord.Rehydrate(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetBoolean(5), r.GetInt32(6)));
        }

        return list;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
