using System.Data.Common;
using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Domain;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

/// <inheritdoc cref="IPlatformAdminInvitations"/>
public sealed class PostgresPlatformAdminInvitations(NpgsqlDataSource dataSource) : IPlatformAdminInvitations
{
    private const string Action = "platform.admin.activate";

    private const string OfPlatform = "(SELECT platform_organization_id FROM platform.setup_state WHERE id = 1)";

    public async Task<OpenPlatformAdminInvitation?> FindOpenAsync(Guid adminId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await ReadOnlyAsync(connection, cancellationToken);
        await using var query = new NpgsqlCommand(
            $"SELECT invitation_request_id, {OfPlatform}, user_ref, invitation_email FROM platform.platform_admins WHERE id = @id AND status = 'Invited' AND invitation_email IS NOT NULL",
            connection,
            transaction);
        query.Parameters.AddWithValue("id", adminId);
        await using var r = await query.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new OpenPlatformAdminInvitation(adminId, r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3)) : null;
    }

    public async Task<bool> IsAwaitingAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await ReadOnlyAsync(connection, cancellationToken);
        await using var query = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT 1 FROM platform.platform_admins WHERE user_ref = @user AND status = 'Invited' AND {OfPlatform} = @org)", connection, transaction);
        query.Parameters.AddWithValue("user", userRef);
        query.Parameters.AddWithValue("org", organizationId);
        return (bool)(await query.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> TryActivateAsync(DbTransaction transaction, Guid organizationId, Guid userRef, Guid requestId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = (NpgsqlConnection)transaction.Connection!;
        var current = (NpgsqlTransaction)transaction;
        var actor = new EventActor("user", userRef);

        // The platform's tables are out of the application role's reach, so this part runs as the platform role (ADR-002 constraint 5), recorded as an entry into it. The
        // caller's role is restored before returning.
        await ExecuteAsync(connection, current, "SET LOCAL ROLE synvro_platform", cancellationToken);
        await AuditOutbox.InsertAsync(connection, current, AuditOutbox.PlatformScopeEntered, null, JsonSerializer.Serialize(new { reason = Action, actor }), correlationId, now, cancellationToken);
        Guid? admin = null;
        string? role = null;
        await using (var update = new NpgsqlCommand(
            // One conditional update: a disable or a second sending holds the row lock, and after it commits the row no longer matches.
            "UPDATE platform.platform_admins SET status = 'Active', invitation_email = NULL, row_version = row_version + 1, updated_at = @now "
            + $"WHERE user_ref = @user AND status = 'Invited' AND invitation_request_id = @request AND {OfPlatform} = @org RETURNING id, role",
            connection,
            current))
        {
            update.Parameters.AddWithValue("now", now);
            update.Parameters.AddWithValue("user", userRef);
            update.Parameters.AddWithValue("request", requestId);
            update.Parameters.AddWithValue("org", organizationId);
            await using var r = await update.ExecuteReaderAsync(cancellationToken);
            if (await r.ReadAsync(cancellationToken))
            {
                (admin, role) = (r.GetGuid(0), r.GetString(1));
            }
        }

        if (admin is { } id)
        {
            await AuditOutbox.InsertAsync(connection, current, AuditOutbox.Recorded, organizationId,
                JsonSerializer.Serialize(new { action = Action, actor, target = new AuditTarget("user", userRef.ToString()), roles = new[] { role } }), correlationId, now, cancellationToken);
            await using var changed = new NpgsqlCommand(
                "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, @type, @payload::jsonb, @cid, @now)", connection, current);
            changed.Parameters.AddWithValue("id", Guid.CreateVersion7());
            changed.Parameters.AddWithValue("org", organizationId);
            changed.Parameters.AddWithValue("type", PlatformEventTypes.AdminChanged);
            changed.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new { actor, data = new PlatformAdminChanged(id, userRef, role!, nameof(PlatformAdminStatus.Active)) }));
            changed.Parameters.AddWithValue("cid", correlationId);
            changed.Parameters.AddWithValue("now", now);
            await changed.ExecuteNonQueryAsync(cancellationToken);
        }

        await ExecuteAsync(connection, current, "SET LOCAL ROLE NONE", cancellationToken);
        return admin is not null;
    }

    private static async Task<NpgsqlTransaction> ReadOnlyAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, transaction, "SET TRANSACTION READ ONLY", cancellationToken);
        await ExecuteAsync(connection, transaction, "SET LOCAL ROLE synvro_platform", cancellationToken);
        return transaction;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
