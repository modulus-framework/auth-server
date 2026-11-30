using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary><paramref name="Completed"/> is false while rows remain that may not go yet. <paramref name="Items"/> counts the rows removed by all runs of the step.</summary>
public sealed record ErasureStepResult(bool Completed, long Items);

/// <summary>
/// Runs a module's erasure step (FR-RLM-010) over a data source that signs in as <c>synvro_eraser</c>. Rows go in batches, each in a transaction of its own that also adds what it
/// removed to the step's row, so that a run that stops part way loses neither work nor count. The step is complete once its row has a time. Running it again is harmless.
/// The database refuses an organization whose erasure has not started: it shows no rows and takes no record.
/// </summary>
public sealed class ErasureStepRunner(NpgsqlDataSource eraser, IClock clock, int batchSize = 500)
{
    public async Task<ErasureStepResult> RunAsync(IOrganizationErasureStep step, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await eraser.OpenConnectionAsync(cancellationToken);
        var recorded = await InTransactionAsync(connection, organizationId, tx => ReadAsync(connection, tx, step.Name, organizationId, cancellationToken), cancellationToken);
        if (recorded is { Completed: true })
        {
            return recorded;
        }

        var remaining = false;
        foreach (var table in step.Tables)
        {
            long removed;
            do
            {
                removed = await InTransactionAsync(connection, organizationId, async tx =>
                {
                    var count = await DeleteBatchAsync(connection, tx, table, organizationId, cancellationToken);
                    if (count > 0)
                    {
                        await RecordAsync(connection, tx, step.Name, organizationId, count, null, cancellationToken);
                    }

                    return count;
                }, cancellationToken);
            }
            while (removed > 0);

            remaining |= await InTransactionAsync(connection, organizationId, async tx =>
            {
                await using var command = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {table.Name} AS t WHERE t.organization_id = @o)", connection, tx);
                command.Parameters.AddWithValue("o", organizationId);
                return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
            }, cancellationToken);
        }

        return await InTransactionAsync(connection, organizationId, async tx =>
        {
            if (!remaining)
            {
                await RecordAsync(connection, tx, step.Name, organizationId, 0, clock.UtcNow, cancellationToken);
            }

            return await ReadAsync(connection, tx, step.Name, organizationId, cancellationToken) ?? new ErasureStepResult(false, 0);
        }, cancellationToken);
    }

    private async Task<long> DeleteBatchAsync(NpgsqlConnection connection, NpgsqlTransaction tx, ErasureTable table, Guid organizationId, CancellationToken cancellationToken)
    {
        // Names and conditions come from the modules' code (ErasureTable), never from input.
        var outer = string.Join(", ", table.Key.Select(k => "d." + k));
        var inner = string.Join(", ", table.Key.Select(k => "t." + k));
        var only = table.Only is null ? string.Empty : $" AND ({table.Only})";
        var sql = $"DELETE FROM {table.Name} AS d WHERE d.organization_id = @o AND ({outer}) IN (SELECT {inner} FROM {table.Name} AS t WHERE t.organization_id = @o{only} LIMIT @n)";
        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("o", organizationId);
        command.Parameters.AddWithValue("n", batchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<ErasureStepResult?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string step, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT completed_at IS NOT NULL, items FROM organizations.erasure_steps WHERE organization_id = @o AND step = @s", connection, tx);
        command.Parameters.AddWithValue("o", organizationId);
        command.Parameters.AddWithValue("s", step);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new ErasureStepResult(reader.GetBoolean(0), reader.GetInt64(1)) : null;
    }

    private static async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string step, Guid organizationId, long items, DateTimeOffset? completedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO organizations.erasure_steps AS s (organization_id, step, items, completed_at) VALUES (@o, @s, @i, @c)
            ON CONFLICT (organization_id, step) DO UPDATE SET items = s.items + excluded.items, completed_at = coalesce(s.completed_at, excluded.completed_at)
            """, connection, tx);
        command.Parameters.AddWithValue("o", organizationId);
        command.Parameters.AddWithValue("s", step);
        command.Parameters.AddWithValue("i", items);
        command.Parameters.Add(new NpgsqlParameter("c", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = completedAt?.ToUniversalTime() ?? (object)DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<T> InTransactionAsync<T>(NpgsqlConnection connection, Guid organizationId, Func<NpgsqlTransaction, Task<T>> work, CancellationToken cancellationToken)
    {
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
}
