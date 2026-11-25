using Npgsql;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>The verified email and locale of one user. Runs as <c>synvro_app</c> with <c>app.organization_id</c> set (RLS), so another organization's user is never found.</summary>
public sealed class PostgresUserContactStore(NpgsqlDataSource dataSource) : IUserContactStore
{
    public async Task<UserContact?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command("SELECT e.email, u.locale FROM users.users u JOIN users.user_emails e ON e.user_id = u.id AND e.verified_at IS NOT NULL WHERE u.id = @u ORDER BY e.verified_at LIMIT 1");
        cmd.Parameters.AddWithValue("u", userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new UserContact(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)) : null;
    }
}
