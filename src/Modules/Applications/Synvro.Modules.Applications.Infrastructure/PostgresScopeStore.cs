using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>Registered scopes inside the command's unit of work (<c>synvro_app</c>, RLS on <c>app.organization_id</c>).</summary>
public sealed class PostgresScopeStore(IDbSession session) : IScopeStore
{
    private const string Columns = "id, organization_id, name, display_name, description, consent_required, row_version, required_permissions";

    public async Task<bool> AddAsync(ScopeRecord scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var cmd = Command("INSERT INTO apps.scopes (id, organization_id, name, display_name, description, consent_required, required_permissions) VALUES (@id, @org, @name, @display, @description, @consent, @permissions) ON CONFLICT DO NOTHING");
        Keys(cmd, scope);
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
        return (await WithClaimsAsync(await ReadAsync(cmd, cancellationToken), cancellationToken)).SingleOrDefault();
    }

    public async Task<IReadOnlyList<ScopeRecord>> ListAsync(int limit, string? after, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT {Columns} FROM apps.scopes WHERE (@after::text IS NULL OR name COLLATE \"C\" > @after::text) ORDER BY name COLLATE \"C\" LIMIT @limit");
        Text(cmd, "after", after);
        cmd.Parameters.AddWithValue("limit", limit);
        return await WithClaimsAsync(await ReadAsync(cmd, cancellationToken), cancellationToken);
    }

    public async Task<ClaimsStored> SetClaimsAsync(ScopeRecord scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        // One writer of mappings per organization at a time, so two cannot both take the last places.
        await using (var hold = Command("SELECT pg_advisory_xact_lock(hashtextextended('apps.scope_claims:' || @org, 0))"))
        {
            hold.Parameters.AddWithValue("org", scope.OrganizationId.ToString());
            await hold.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var clear = Command("DELETE FROM apps.scope_claims WHERE scope_id = @scope"))
        {
            clear.Parameters.AddWithValue("scope", scope.Id);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var count = Command("SELECT count(*) FROM apps.scope_claims"))
        {
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! + scope.Claims.Count > ScopeClaim.MaxPerOrganization)
            {
                return ClaimsStored.OverLimit;
            }
        }

        foreach (var (claim, position) in scope.Claims.Select((c, i) => (c, i)))
        {
            await using var insert = Command("INSERT INTO apps.scope_claims (id, organization_id, scope_id, position, claim, kind, attribute, value) VALUES (@id, @org, @scope, @position, @claim, @kind, @attribute, @value) ON CONFLICT (organization_id, claim) DO NOTHING");
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("org", scope.OrganizationId);
            insert.Parameters.AddWithValue("scope", scope.Id);
            insert.Parameters.AddWithValue("position", position);
            insert.Parameters.AddWithValue("claim", claim.Claim);
            insert.Parameters.AddWithValue("kind", claim.Kind);
            Text(insert, "attribute", claim.Attribute);
            insert.Parameters.Add(new NpgsqlParameter("value", NpgsqlDbType.Jsonb) { Value = (object?)claim.ValueJson ?? DBNull.Value });
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                return ClaimsStored.Taken;
            }
        }

        return ClaimsStored.Stored;
    }

    public async Task<bool> UpdateAsync(ScopeRecord scope, int expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var cmd = Command("UPDATE apps.scopes SET display_name = @display, description = @description, consent_required = @consent, required_permissions = @permissions, updated_at = now(), row_version = row_version + 1 WHERE id = @id AND row_version = @expected");
        cmd.Parameters.AddWithValue("id", scope.Id);
        cmd.Parameters.AddWithValue("expected", expectedVersion);
        Keys(cmd, scope);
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

    private async Task<IReadOnlyList<ScopeRecord>> WithClaimsAsync(IReadOnlyList<ScopeRecord> scopes, CancellationToken cancellationToken)
    {
        if (scopes.Count == 0)
        {
            return scopes;
        }

        await using var cmd = Command("SELECT scope_id, claim, attribute, value::text FROM apps.scope_claims WHERE scope_id = ANY(@scopes) ORDER BY scope_id, position");
        cmd.Parameters.Add(new NpgsqlParameter("scopes", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = scopes.Select(s => s.Id).ToArray() });
        var claims = new Dictionary<Guid, List<ScopeClaim>>();
        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await r.ReadAsync(cancellationToken))
            {
                if (!claims.TryGetValue(r.GetGuid(0), out var list))
                {
                    claims[r.GetGuid(0)] = list = [];
                }

                list.Add(new ScopeClaim(r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
            }
        }

        return [.. scopes.Select(s => claims.TryGetValue(s.Id, out var own)
            ? ScopeRecord.Rehydrate(s.Id, s.OrganizationId, s.Name, s.DisplayName, s.Description, s.ConsentRequired, s.RowVersion, own, s.RequiredPermissions)
            : s)];
    }

    private static void Keys(NpgsqlCommand cmd, ScopeRecord scope) =>
        cmd.Parameters.Add(new NpgsqlParameter("permissions", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = scope.RequiredPermissions.ToArray() });

    private static void Text(NpgsqlCommand cmd, string name, string? value) =>
        cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });

    private static async Task<IReadOnlyList<ScopeRecord>> ReadAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        var list = new List<ScopeRecord>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(ScopeRecord.Rehydrate(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetBoolean(5), r.GetInt32(6), requiredPermissions: r.GetFieldValue<string[]>(7)));
        }

        return list;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
