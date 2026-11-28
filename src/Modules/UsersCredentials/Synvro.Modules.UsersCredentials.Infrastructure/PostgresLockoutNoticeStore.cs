using Npgsql;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>One row per user and type of lock: the last lock that was told. Runs as <c>synvro_app</c> with <c>app.organization_id</c> set (RLS).</summary>
public sealed class PostgresLockoutNoticeStore(NpgsqlDataSource dataSource) : ILockoutNoticeStore
{
    public static readonly TimeSpan Quiet = TimeSpan.FromHours(24);

    public async Task<bool> ClaimAsync(Guid organizationId, Guid userId, string lockType, Guid eventId, DateTimeOffset lockedAt, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        // One statement, so that two workers cannot both find the day free.
        await using var cmd = scope.Command(
            """
            INSERT INTO users.lockout_notices AS n (user_id, lock_type, organization_id, event_id, locked_at) VALUES (@user, @type, @org, @event, @at)
            ON CONFLICT (user_id, lock_type) DO UPDATE SET event_id = @event, locked_at = @at WHERE n.event_id = @event OR n.locked_at <= @before
            """);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("type", lockType);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("event", eventId);
        cmd.Parameters.AddWithValue("at", lockedAt);
        cmd.Parameters.AddWithValue("before", lockedAt - Quiet);
        var claimed = await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
        await scope.CommitAsync(cancellationToken);
        return claimed;
    }
}
