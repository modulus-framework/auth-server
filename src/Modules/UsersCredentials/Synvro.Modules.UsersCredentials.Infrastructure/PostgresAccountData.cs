using System.Text;
using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Deletion requests, in the caller's unit of work.</summary>
public sealed class PostgresAccountDeletionStore(IDbSession session) : IAccountDeletionStore
{
    public async Task<PendingDeletion?> FindPendingAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT requested_at, scheduled_for FROM users.deletion_requests WHERE user_id = @u AND cancelled_at IS NULL AND completed_at IS NULL");
        cmd.Parameters.AddWithValue("u", userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new PendingDeletion(reader.GetFieldValue<DateTimeOffset>(0), reader.GetFieldValue<DateTimeOffset>(1)) : null;
    }

    public async Task AddAsync(Guid organizationId, Guid userId, PendingDeletion pending, string correlationId, CancellationToken cancellationToken)
    {
        await using (var cmd = Command("INSERT INTO users.deletion_requests (user_id, organization_id, requested_at, scheduled_for) VALUES (@u, @o, @at, @for) ON CONFLICT (user_id) DO UPDATE SET requested_at = @at, scheduled_for = @for, cancelled_at = NULL"))
        {
            cmd.Parameters.AddWithValue("u", userId);
            cmd.Parameters.AddWithValue("o", organizationId);
            cmd.Parameters.AddWithValue("at", pending.RequestedAt);
            cmd.Parameters.AddWithValue("for", pending.ScheduledFor);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await AccountDataAudit.WriteAsync(session.Connection, session.Transaction, "user.deletion.request", organizationId, userId, correlationId, pending.RequestedAt, cancellationToken);
        await StoreEvents.AppendAsync(
            session.Connection, session.Transaction, UserEventTypes.DeletionRequested, organizationId, new EventActor("user", userId), new UserDeletionRequested(userId, pending.ScheduledFor), correlationId, pending.RequestedAt, cancellationToken);
    }

    public async Task CancelAsync(Guid organizationId, Guid userId, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("UPDATE users.deletion_requests SET cancelled_at = @now WHERE user_id = @u AND cancelled_at IS NULL AND completed_at IS NULL");
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("now", now);
        if (await cmd.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            await AccountDataAudit.WriteAsync(session.Connection, session.Transaction, "user.deletion.cancel", organizationId, userId, correlationId, now, cancellationToken);
        }
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}

internal static class AccountDataAudit
{
    /// <summary>A person acting on their own account: they are the actor and the target.</summary>
    public static Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string action, Guid organizationId, Guid userId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken) =>
        AuditOutbox.InsertAsync(connection, transaction, AuditOutbox.Recorded, organizationId,
            JsonSerializer.Serialize(new { action, actor = new { Type = "user", Id = userId }, target = new { Type = "user", Id = userId } }), correlationId, now, cancellationToken);
}

/// <summary>Data exports. The document is built from each module's step when it is downloaded; none is stored.</summary>
public sealed class PostgresDataExportStore(NpgsqlDataSource dataSource, IEnumerable<PersonalDataStep> steps) : IDataExportStore
{
    public async Task<bool> AddAsync(Guid organizationId, Guid userId, Guid exportId, DateTimeOffset now, DateTimeOffset expiresAt, int limit, DateTimeOffset since, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        // One at a time per person, so that requests sent together cannot pass the limit.
        await using (var held = scope.Command("SELECT pg_advisory_xact_lock(hashtextextended('users.data_exports:' || @u::text, 0))"))
        {
            held.Parameters.AddWithValue("u", userId);
            await held.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var old = scope.Command("DELETE FROM users.data_exports WHERE user_id = @u AND requested_at < @since AND expires_at < @now"))
        {
            old.Parameters.AddWithValue("u", userId);
            old.Parameters.AddWithValue("since", since);
            old.Parameters.AddWithValue("now", now);
            await old.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var made = scope.Command("SELECT count(*) FROM users.data_exports WHERE user_id = @u AND requested_at > @since"))
        {
            made.Parameters.AddWithValue("u", userId);
            made.Parameters.AddWithValue("since", since);
            if (Convert.ToInt32(await made.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) >= limit)
            {
                return false;
            }
        }

        await using (var add = scope.Command("INSERT INTO users.data_exports (id, organization_id, user_id, requested_at, expires_at) VALUES (@id, @o, @u, @now, @until)"))
        {
            add.Parameters.AddWithValue("id", exportId);
            add.Parameters.AddWithValue("o", organizationId);
            add.Parameters.AddWithValue("u", userId);
            add.Parameters.AddWithValue("now", now);
            add.Parameters.AddWithValue("until", expiresAt);
            await add.ExecuteNonQueryAsync(cancellationToken);
        }

        await AccountDataAudit.WriteAsync(scope.Connection, scope.Transaction, "user.data_export.request", organizationId, userId, correlationId, now, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<string?> BuildAsync(Guid organizationId, Guid userId, Guid exportId, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        await using (var live = scope.Command("SELECT 1 FROM users.data_exports WHERE id = @id AND user_id = @u AND expires_at > @now"))
        {
            live.Parameters.AddWithValue("id", exportId);
            live.Parameters.AddWithValue("u", userId);
            live.Parameters.AddWithValue("now", now);
            if (await live.ExecuteScalarAsync(cancellationToken) is null)
            {
                return null;
            }
        }

        var document = new StringBuilder("{\"generatedAt\":").Append(JsonSerializer.Serialize(now));
        foreach (var step in steps.Where(s => s.ExportSql is not null))
        {
            await using var section = scope.Command(step.ExportSql!);
            section.Parameters.AddWithValue("u", userId);
            document.Append(',').Append(JsonSerializer.Serialize(step.Name)).Append(':').Append(await section.ExecuteScalarAsync(cancellationToken) as string ?? "null");
        }

        await AccountDataAudit.WriteAsync(scope.Connection, scope.Transaction, "user.data_export.download", organizationId, userId, correlationId, now, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return document.Append('}').ToString();
    }
}
