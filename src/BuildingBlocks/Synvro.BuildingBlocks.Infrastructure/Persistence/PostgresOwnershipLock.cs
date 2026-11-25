using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>One installation-wide advisory lock, released when the current transaction ends. Ownership changes are rare, so one lock for all of them is enough.</summary>
public sealed class PostgresOwnershipLock(IDbSession session) : IOwnershipLock
{
    public async Task AcquireAsync(CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('synvro.ownership', 0))", session.Connection, session.Transaction);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
