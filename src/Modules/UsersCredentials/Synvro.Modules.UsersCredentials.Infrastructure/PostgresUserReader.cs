using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Reads users inside the query's unit of work (<c>synvro_app</c>, RLS on the current organization).</summary>
public sealed class PostgresUserReader(IDbSession session) : IUserReader
{
    /// <summary>A self-registration whose address is confirmed and whose user nobody has activated.</summary>
    internal const string AwaitingApproval =
        "(u.status = 'Pending' AND EXISTS (SELECT 1 FROM users.registration_tokens t WHERE t.user_id = u.id) AND EXISTS (SELECT 1 FROM users.user_emails v WHERE v.user_id = u.id AND v.verified_at IS NOT NULL))";

    private const string Select =
        "SELECT u.id, u.username, u.status, e.email, (e.verified_at IS NOT NULL), u.display_name, u.locale, u.timezone, u.created_at, u.attributes_jsonb::text, u.row_version, COALESCE(c.must_change, false), " + AwaitingApproval + " " +
        "FROM users.users u LEFT JOIN users.user_emails e ON e.user_id = u.id AND e.is_primary LEFT JOIN users.password_credentials c ON c.user_id = u.id ";

    public async Task<UserDto?> GetAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(Select + "WHERE u.id = @id", session.Connection, session.Transaction);
        cmd.Parameters.AddWithValue("id", userId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Map(r) : null;
    }

    public async Task<IReadOnlyList<UserDto>> ListAsync(UserSearch search, int limit, Guid? after, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(search);
        var conditions = new List<string> { "(@after::uuid IS NULL OR u.id > @after::uuid)" };
        if (search.Status is not null)
        {
            conditions.Add("u.status = @status");
        }

        if (search.Text is not null)
        {
            conditions.Add("(lower(u.username) LIKE @text OR lower(u.display_name) LIKE @text OR EXISTS (SELECT 1 FROM users.user_emails x WHERE x.user_id = u.id AND x.email_normalized LIKE @text))");
        }

        if (search.Email is not null)
        {
            conditions.Add("EXISTS (SELECT 1 FROM users.user_emails x WHERE x.user_id = u.id AND x.email_normalized LIKE @email)");
        }

        // The conditions are the fixed texts above; what was searched for travels in parameters.
        await using var cmd = new NpgsqlCommand(Select + "WHERE " + string.Join(" AND ", conditions) + " ORDER BY u.id LIMIT @limit", session.Connection, session.Transaction);
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        if (search.Status is { } status)
        {
            cmd.Parameters.AddWithValue("status", status);
        }

        if (search.Text is { } text)
        {
            cmd.Parameters.AddWithValue("text", BeginsWith(text));
        }

        if (search.Email is { } email)
        {
            cmd.Parameters.AddWithValue("email", BeginsWith(email));
        }

        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var list = new List<UserDto>();
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(Map(r));
        }

        return list;
    }

    // The LIKE wildcards in what was typed are ordinary characters.
    private static string BeginsWith(string value) =>
        value.ToLowerInvariant().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";

    private static UserDto Map(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetBoolean(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetFieldValue<DateTimeOffset>(8), System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(r.GetString(9)), r.GetInt32(10), r.GetBoolean(11), r.GetBoolean(12));
}
