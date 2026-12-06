using Npgsql;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

public enum RequeueOutcome
{
    Requeued,
    NotFound,
    NotDeadLettered,
    UnknownOperator,
}

/// <summary>
/// Puts one dead-lettered event back for the dispatcher (FR-OPS-004, G-44). It touches exactly one message and only one that was given up; the act is recorded in the audit chain of the
/// message's organization (the platform's when it has none) in the same transaction, by the active platform administrator who gave the command (their user id, not a name) with the message id as target and no free text (Constitution IV). Runs as <c>synvro_app</c> through
/// <c>synvro_platform</c>, like the dispatcher, because it reads across organizations.
/// </summary>
public static class OutboxRequeue
{
    public const string AuditAction = "outbox.dead_letter.requeue";

    public const string TargetType = "outbox_message";

    public const string DiscardAuditAction = "outbox.dead_letter.discard";

    public static Task<RequeueOutcome> RunAsync(NpgsqlDataSource dataSource, Guid messageId, Guid operatorUserId, DateTimeOffset now, CancellationToken cancellationToken) =>
        ChangeAsync(dataSource, messageId, operatorUserId, now, discard: false, cancellationToken);

    /// <summary>Gives a dead-lettered event up for good: state <c>Discarded</c>, content emptied, never dispatched again. Same guards and audit as the requeue.</summary>
    public static Task<RequeueOutcome> DiscardAsync(NpgsqlDataSource dataSource, Guid messageId, Guid operatorUserId, DateTimeOffset now, CancellationToken cancellationToken) =>
        ChangeAsync(dataSource, messageId, operatorUserId, now, discard: true, cancellationToken);

    private static async Task<RequeueOutcome> ChangeAsync(NpgsqlDataSource dataSource, Guid messageId, Guid operatorUserId, DateTimeOffset now, bool discard, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", connection, transaction))
        {
            await role.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var admin = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM platform.platform_admins WHERE user_ref = @u AND status = 'Active')", connection, transaction))
        {
            admin.Parameters.AddWithValue("u", operatorUserId);
            if (!(bool)(await admin.ExecuteScalarAsync(cancellationToken))!)
            {
                await transaction.RollbackAsync(cancellationToken);
                return RequeueOutcome.UnknownOperator;
            }
        }

        Guid? organization;
        bool found;
        await using (var update = new NpgsqlCommand(
            discard
                ? "UPDATE core.outbox_messages SET state = 'Discarded', payload = '{}'::jsonb WHERE id = @id AND state = 'DeadLettered' RETURNING organization_id"
                : "UPDATE core.outbox_messages SET state = 'Pending', attempts = 0, available_at = @now, last_error = NULL WHERE id = @id AND state = 'DeadLettered' RETURNING organization_id",
            connection,
            transaction))
        {
            if (!discard)
            {
                update.Parameters.AddWithValue("now", now);
            }

            update.Parameters.AddWithValue("id", messageId);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            found = await reader.ReadAsync(cancellationToken);
            organization = found && !reader.IsDBNull(0) ? reader.GetGuid(0) : null;
        }

        if (!found)
        {
            await using var exists = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM core.outbox_messages WHERE id = @id)", connection, transaction);
            exists.Parameters.AddWithValue("id", messageId);
            var known = (bool)(await exists.ExecuteScalarAsync(cancellationToken))!;
            await transaction.RollbackAsync(cancellationToken);
            return known ? RequeueOutcome.NotDeadLettered : RequeueOutcome.NotFound;
        }

        await OutboxAudit.AppendAsync(connection, transaction, organization, new AuditEntry(discard ? DiscardAuditAction : AuditAction, "platform_admin", operatorUserId, TargetType, messageId), null, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return RequeueOutcome.Requeued;
    }
}
