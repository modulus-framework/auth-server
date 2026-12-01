using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Reads users inside the query's unit of work (<c>synvro_app</c>, RLS on the current organization).</summary>
public sealed class PostgresUserReader(IDbSession session) : IUserReader
{
    private const string Select =
        "SELECT u.id, u.username, u.status, e.email, (e.verified_at IS NOT NULL), u.display_name, u.locale, u.timezone, u.created_at, u.attributes_jsonb::text, u.row_version, COALESCE(c.must_change, false) " +
        "FROM users.users u LEFT JOIN users.user_emails e ON e.user_id = u.id AND e.is_primary LEFT JOIN users.password_credentials c ON c.user_id = u.id ";

    public async Task<UserDto?> GetAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(Select + "WHERE u.id = @id", session.Connection, session.Transaction);
        cmd.Parameters.AddWithValue("id", userId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Map(r) : null;
    }

    public async Task<IReadOnlyList<UserDto>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(Select + "WHERE (@after::uuid IS NULL OR u.id > @after::uuid) ORDER BY u.id LIMIT @limit", session.Connection, session.Transaction);
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var list = new List<UserDto>();
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(Map(r));
        }

        return list;
    }

    private static UserDto Map(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetBoolean(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetFieldValue<DateTimeOffset>(8), System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(r.GetString(9)), r.GetInt32(10), r.GetBoolean(11));
}
