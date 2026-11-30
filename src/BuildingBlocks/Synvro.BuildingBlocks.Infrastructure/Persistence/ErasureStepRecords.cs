using Npgsql;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The rows of <c>organizations.erasure_steps</c> (FR-RLM-010), read and written as <c>synvro_eraser</c>. Everything runs in a transaction that has the organization in context. The
/// database records a step in the platform's audit trail as it gets its time of completion.
/// </summary>
public static class ErasureStepRecords
{
    public static async Task<T> InTransactionAsync<T>(NpgsqlConnection connection, Guid organizationId, Func<NpgsqlTransaction, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(work);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @id, true)", connection, tx))
        {
            set.Parameters.AddWithValue("id", organizationId.ToString());
            await set.ExecuteScalarAsync(cancellationToken);
        }

        var result = await work(tx);
        await tx.CommitAsync(cancellationToken);
        return result;
    }

    public static async Task<ErasureStepResult?> ReadAsync(NpgsqlTransaction tx, string step, Guid organizationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tx);
        await using var command = new NpgsqlCommand("SELECT completed_at IS NOT NULL, items FROM organizations.erasure_steps WHERE organization_id = @o AND step = @s", tx.Connection, tx);
        command.Parameters.AddWithValue("o", organizationId);
        command.Parameters.AddWithValue("s", step);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new ErasureStepResult(reader.GetBoolean(0), reader.GetInt64(1)) : null;
    }

    /// <summary>Adds <paramref name="items"/> to the step's count, and completes the step if <paramref name="completedAt"/> is given.</summary>
    public static async Task AddAsync(NpgsqlTransaction tx, string step, Guid organizationId, long items, DateTimeOffset? completedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tx);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO organizations.erasure_steps AS s (organization_id, step, items, completed_at) VALUES (@o, @s, @i, @c)
            ON CONFLICT (organization_id, step) DO UPDATE SET items = s.items + excluded.items, completed_at = coalesce(s.completed_at, excluded.completed_at)
            """, tx.Connection, tx);
        command.Parameters.AddWithValue("o", organizationId);
        command.Parameters.AddWithValue("s", step);
        command.Parameters.AddWithValue("i", items);
        command.Parameters.Add(new NpgsqlParameter("c", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = completedAt?.ToUniversalTime() ?? (object)DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Makes the next run do the step again. Its count stays.</summary>
    public static async Task ReopenAsync(NpgsqlTransaction tx, string step, Guid organizationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tx);
        await using var command = new NpgsqlCommand("UPDATE organizations.erasure_steps SET completed_at = NULL WHERE organization_id = @o AND step = @s", tx.Connection, tx);
        command.Parameters.AddWithValue("o", organizationId);
        command.Parameters.AddWithValue("s", step);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
