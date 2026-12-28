using Npgsql;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Application;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>
/// Role lookups that run before a unit of work exists (the authorizer): a READ ONLY transaction as <c>synvro_app</c> with <c>app.organization_id</c> set, so RLS limits every row to the
/// current organization. Group-derived roles are added when module 005 provides <c>IGroupDirectory</c>.
/// </summary>
public sealed class PostgresRoleReader(NpgsqlDataSource dataSource) : ISubjectRoleDirectory, ICustomRoleStore, IRoleNameReader
{
    public async Task<IReadOnlyDictionary<string, string>> NamesAsync(Guid organizationId, CancellationToken cancellationToken) =>
        (await ReadAsync(organizationId, "SELECT id::text, name FROM authz.roles", _ => { }, r => (Id: r.GetString(0), Name: r.GetString(1)), cancellationToken))
            .ToDictionary(r => r.Id, r => r.Name, StringComparer.Ordinal);

    public async Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken cancellationToken)
    {
        if (actor.Id is not { } subject)
        {
            return [];
        }

        return await ReadAsync(organizationId,
            "SELECT DISTINCT role_ref FROM authz.role_assignments WHERE subject_type = @type AND subject_id = @subject AND scope_type = 'organization'",
            c =>
            {
                c.Parameters.AddWithValue("subject", subject);
                c.Parameters.AddWithValue("type", actor.Type == "client" ? "client" : "user");
            },
            r => r.GetString(0),
            cancellationToken);
    }

    public async Task<IReadOnlyList<RoleDefinition>> ListAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var rows = await ReadAsync(organizationId,
            """
            SELECT r.id::text, r.parent_role_id::text, p.permission_key
            FROM authz.roles r LEFT JOIN authz.role_permissions p ON p.role_id = r.id
            """,
            _ => { },
            r => (Id: r.GetString(0), Parent: r.IsDBNull(1) ? null : r.GetString(1), Permission: r.IsDBNull(2) ? null : r.GetString(2)),
            cancellationToken);
        return rows.GroupBy(r => (r.Id, r.Parent))
            .Select(g => new RoleDefinition(g.Key.Id, g.Key.Parent, g.Where(x => x.Permission is not null).Select(x => x.Permission!).ToHashSet(StringComparer.Ordinal), BuiltIn: false))
            .ToList();
    }

    private async Task<IReadOnlyList<T>> ReadAsync<T>(Guid organizationId, string sql, Action<NpgsqlCommand> bind, Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        bind(cmd);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var result = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(map(reader));
        }

        return result;
    }
}
