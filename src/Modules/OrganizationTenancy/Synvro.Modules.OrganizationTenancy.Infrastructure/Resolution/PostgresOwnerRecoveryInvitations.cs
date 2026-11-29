using System.Data.Common;
using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <inheritdoc cref="IOrganizationOwnerRecoveryInvitations"/>
public sealed class PostgresOwnerRecoveryInvitations(NpgsqlDataSource dataSource, IOwnerRecoveryParties parties) : IOrganizationOwnerRecoveryInvitations
{
    private const string Action = "organization.owner_recovery.accept";

    public async Task<InvitedOwnerRecovery?> FindInvitedAsync(Guid organizationId, Guid recoveryId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Like the other readers of the tenant root: platform role in a READ ONLY transaction.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await ExecuteAsync(connection, transaction, sql, cancellationToken);
        }

        await using var query = new NpgsqlCommand(
            "SELECT r.email, o.issuer, r.invitation_expires_at FROM organizations.owner_recoveries r JOIN organizations.organizations o ON o.id = r.organization_id "
            + "WHERE r.organization_id = @org AND r.id = @id AND r.status = 'Invited' AND r.invitation_expires_at > @now AND o.status = 'Active'",
            connection,
            transaction);
        query.Parameters.AddWithValue("org", organizationId);
        query.Parameters.AddWithValue("id", recoveryId);
        query.Parameters.AddWithValue("now", now);
        await using var r = await query.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new InvitedOwnerRecovery(recoveryId, r.GetString(0), new Uri(r.GetString(1)), r.GetFieldValue<DateTimeOffset>(2)) : null;
    }

    public async Task<bool> TryAcceptAsync(DbTransaction transaction, Guid organizationId, Guid recoveryId, Guid userId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = (NpgsqlConnection)transaction.Connection!;
        var current = (NpgsqlTransaction)transaction;
        var platform = await parties.PlatformOrganizationIdAsync(cancellationToken)
            ?? throw new InvalidOperationException("No Platform Organization to record the acceptance of an owner recovery in.");
        var actor = new EventActor("user", userId);

        // The recovery and the platform's trail are out of the application role's reach, so this part runs as the platform role (ADR-002 constraint 5), recorded as an entry
        // into it. Every statement names the organization. The caller's role is restored before returning.
        await ExecuteAsync(connection, current, "SET LOCAL ROLE synvro_platform", cancellationToken);
        await AuditOutbox.InsertAsync(connection, current, AuditOutbox.PlatformScopeEntered, null,
            JsonSerializer.Serialize(new { reason = Action, actor }), correlationId, now, cancellationToken);
        bool accepted;
        await using (var update = new NpgsqlCommand(
            // One conditional update: a cancellation that holds the row lock wins, and after it commits the status no longer matches.
            "UPDATE organizations.owner_recoveries SET status = 'Accepted', email = NULL, closed_at = @now, row_version = row_version + 1 "
            + "WHERE organization_id = @org AND id = @id AND status = 'Invited' AND invitation_expires_at > @now "
            + "AND EXISTS (SELECT 1 FROM organizations.organizations o WHERE o.id = @org AND o.status = 'Active')",
            connection,
            current))
        {
            update.Parameters.AddWithValue("org", organizationId);
            update.Parameters.AddWithValue("id", recoveryId);
            update.Parameters.AddWithValue("now", now);
            accepted = await update.ExecuteNonQueryAsync(cancellationToken) == 1;
        }

        if (accepted)
        {
            // The same record in both trails (AS-RLM-27): ids only.
            var payload = JsonSerializer.Serialize(new { action = Action, actor, target = new AuditTarget("organization", organizationId.ToString()) });
            foreach (var chain in new[] { platform, organizationId })
            {
                await AuditOutbox.InsertAsync(connection, current, AuditOutbox.Recorded, chain, payload, correlationId, now, cancellationToken);
            }
        }

        await ExecuteAsync(connection, current, "SET LOCAL ROLE NONE", cancellationToken);
        return accepted;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
