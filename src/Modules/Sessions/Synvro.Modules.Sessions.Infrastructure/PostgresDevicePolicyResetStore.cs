using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Infrastructure;

/// <summary>FR-SES-015. The platform role sees every organization, so each statement names the organization.</summary>
public sealed class PostgresDevicePolicyResetStore(IDbSession session, PlatformScope platformScope) : IDevicePolicyResetStore
{
    private const string Select =
        "SELECT id, requested_by, reason, ticket_reference, requested_at, first_approver, first_approver_is_owner FROM sessions.device_policy_resets "
        + "WHERE organization_id = @o AND closed_at IS NULL";

    public async Task<string?> ModeAsync(Guid organization, CancellationToken cancellationToken)
    {
        await using var command = await CommandAsync(
            "SELECT mode FROM sessions.device_policies WHERE organization_id = @o AND scope_type = 'organization'", organization, cancellationToken);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<bool> AddAsync(Guid organization, StoredDevicePolicyReset request, DateTimeOffset lapsed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using (var close = await CommandAsync(
            "UPDATE sessions.device_policy_resets SET closed_at = requested_at WHERE organization_id = @o AND closed_at IS NULL AND requested_at <= @lapsed", organization, cancellationToken))
        {
            close.Parameters.AddWithValue("lapsed", lapsed);
            await close.ExecuteNonQueryAsync(cancellationToken);
        }

        // ON CONFLICT on the partial index: a refused request leaves the transaction usable, so the command can still write its audit record.
        await using var command = await CommandAsync(
            """
            INSERT INTO sessions.device_policy_resets (id, organization_id, requested_by, reason, ticket_reference, requested_at)
            VALUES (@id, @o, @by, @reason, @ticket, @at)
            ON CONFLICT (organization_id) WHERE closed_at IS NULL DO NOTHING
            """,
            organization,
            cancellationToken);
        command.Parameters.AddWithValue("id", request.Id);
        command.Parameters.AddWithValue("by", request.RequestedBy);
        command.Parameters.AddWithValue("reason", request.Reason);
        command.Parameters.AddWithValue("ticket", request.TicketReference);
        command.Parameters.AddWithValue("at", request.RequestedAt);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<StoredDevicePolicyReset?> LockAsync(Guid organization, Guid id, CancellationToken cancellationToken)
    {
        await using var command = await CommandAsync(Select + " AND id = @id FOR UPDATE", organization, cancellationToken);
        command.Parameters.AddWithValue("id", id);
        var found = await ReadAsync(command, cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public async Task<IReadOnlyList<StoredDevicePolicyReset>> OpenAsync(Guid organization, DateTimeOffset lapsed, CancellationToken cancellationToken)
    {
        await using var command = await CommandAsync(Select + " AND requested_at > @lapsed", organization, cancellationToken);
        command.Parameters.AddWithValue("lapsed", lapsed);
        return await ReadAsync(command, cancellationToken);
    }

    public async Task ApproveFirstAsync(Guid organization, Guid id, Guid approver, bool isOwner, CancellationToken cancellationToken)
    {
        await using var command = await CommandAsync(
            "UPDATE sessions.device_policy_resets SET first_approver = @by, first_approver_is_owner = @owner WHERE organization_id = @o AND id = @id", organization, cancellationToken);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("by", approver);
        command.Parameters.AddWithValue("owner", isOwner);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CompleteAsync(Guid organization, Guid id, Guid approver, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var close = await CommandAsync(
            "UPDATE sessions.device_policy_resets SET second_approver = @by, closed_at = @now WHERE organization_id = @o AND id = @id", organization, cancellationToken))
        {
            close.Parameters.AddWithValue("id", id);
            close.Parameters.AddWithValue("by", approver);
            close.Parameters.AddWithValue("now", now);
            await close.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = await CommandAsync(
            """
            UPDATE sessions.device_policies SET mode = @mode, reason = NULL, row_version = row_version + 1, updated_at = @now
            WHERE organization_id = @o AND scope_type = 'organization' AND mode = 'enforce'
            """,
            organization,
            cancellationToken);
        command.Parameters.AddWithValue("mode", DeviceModes.Monitor);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<StoredDevicePolicyReset>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var found = new List<StoredDevicePolicyReset>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new StoredDevicePolicyReset(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5), !reader.IsDBNull(6) && reader.GetBoolean(6)));
        }

        return found;
    }

    private bool _entered;

    /// <summary>The store lives for one request or command, so for one transaction.</summary>
    private async Task<NpgsqlCommand> CommandAsync(string sql, Guid organization, CancellationToken cancellationToken)
    {
        if (!_entered)
        {
            await platformScope.EnterAsync("device policy reset of another organization", cancellationToken);
            _entered = true;
        }

        var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("o", organization);
        return command;
    }
}
