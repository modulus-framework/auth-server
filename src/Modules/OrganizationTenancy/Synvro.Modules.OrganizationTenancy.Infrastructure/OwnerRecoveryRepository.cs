using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure;

/// <summary>PostgreSQL storage of owner recoveries. The platform role sees every organization, so each statement names the organization.</summary>
public sealed class OwnerRecoveryRepository(IDbSession session, PlatformScope platformScope) : IOwnerRecoveryRepository
{
    private const string Select =
        "SELECT id, status, email, reason, ticket_reference, requested_by, first_approver, first_approver_is_owner, second_approver, requested_at, approved_at, invitation_expires_at, row_version, requested_owners "
        + "FROM organizations.owner_recoveries WHERE organization_id = @org";

    private Guid? _scopeEnteredIn;

    public async Task<bool> AddAsync(Guid id, OrganizationId organization, OwnerRecovery recovery, IReadOnlyList<Guid> requestedOwners, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        await EnterScopeAsync("organization.owner_recovery.request", cancellationToken);
        // ON CONFLICT on the partial index: a refused request leaves the transaction usable, so the command can still write its audit record.
        await using var cmd = Command(
            """
            INSERT INTO organizations.owner_recoveries (id, organization_id, status, email, reason, ticket_reference, requested_by, requested_at, requested_owners)
            VALUES (@id, @org, @status, @email, @reason, @ticket, @by, @at, @owners)
            ON CONFLICT (organization_id) WHERE status IN ('AwaitingApproval', 'Waiting', 'Invited') DO NOTHING
            """);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("org", organization.Value);
        cmd.Parameters.AddWithValue("status", recovery.Status.ToString());
        cmd.Parameters.Add(Nullable("email", NpgsqlDbType.Text, recovery.Email));
        cmd.Parameters.AddWithValue("reason", recovery.Reason);
        cmd.Parameters.AddWithValue("ticket", recovery.TicketReference);
        cmd.Parameters.AddWithValue("by", recovery.RequestedBy);
        cmd.Parameters.AddWithValue("at", recovery.RequestedAt);
        cmd.Parameters.AddWithValue("owners", requestedOwners.ToArray());
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<StoredOwnerRecovery?> LockAsync(OrganizationId organization, Guid id, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.owner_recovery.change", cancellationToken);
        await using var cmd = Command(Select + " AND id = @id FOR UPDATE");
        cmd.Parameters.AddWithValue("org", organization.Value);
        cmd.Parameters.AddWithValue("id", id);
        var found = await ReadAsync(cmd, organization, cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public async Task<IReadOnlyList<StoredOwnerRecovery>> ListAsync(OrganizationId organization, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.owner_recovery.read", cancellationToken);
        await using var cmd = Command(Select + " ORDER BY requested_at DESC, id DESC");
        cmd.Parameters.AddWithValue("org", organization.Value);
        return await ReadAsync(cmd, organization, cancellationToken);
    }

    public async Task<IReadOnlyList<DueOwnerRecovery>> DueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.owner_recovery.due", cancellationToken);
        // The same limits as OwnerRecovery.ExpireIfDue, which the command applies again under the row lock.
        await using var cmd = Command(
            """
            SELECT r.organization_id, r.id, o.status = 'Active', r.status = 'Waiting'
            FROM organizations.owner_recoveries r JOIN organizations.organizations o ON o.id = r.organization_id
            WHERE r.status IN ('AwaitingApproval', 'Waiting', 'Invited')
              AND (o.status <> 'Active'
                   OR (r.status = 'AwaitingApproval' AND r.requested_at <= @requested_by_then)
                   OR (r.status = 'Waiting' AND r.approved_at <= @approved_by_then)
                   OR (r.status = 'Invited' AND r.invitation_expires_at <= @now))
            ORDER BY r.requested_at, r.id
            """);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("requested_by_then", now - OwnerRecovery.ApprovalWindow);
        cmd.Parameters.AddWithValue("approved_by_then", now - OwnerRecovery.WaitingPeriod);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var due = new List<DueOwnerRecovery>();
        while (await r.ReadAsync(cancellationToken))
        {
            var step = !r.GetBoolean(2) ? OwnerRecoveryDueStep.CloseInactive : r.GetBoolean(3) ? OwnerRecoveryDueStep.Invite : OwnerRecoveryDueStep.Expire;
            due.Add(new DueOwnerRecovery(new OrganizationId(r.GetGuid(0)), r.GetGuid(1), step));
        }

        return due;
    }

    public async Task<bool> UpdateAsync(StoredOwnerRecovery stored, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stored);
        await EnterScopeAsync("organization.owner_recovery.change", cancellationToken);
        var recovery = stored.Recovery;
        // The address is only ever kept or erased, never replaced.
        await using var cmd = Command(
            """
            UPDATE organizations.owner_recoveries
            SET status = @status, email = CASE WHEN @open THEN email END, first_approver = @first, first_approver_is_owner = @first_is_owner, second_approver = @second,
                approved_at = @approved, invitation_expires_at = @expires, closed_at = CASE WHEN @open THEN NULL ELSE COALESCE(closed_at, @now) END, row_version = row_version + 1
            WHERE organization_id = @org AND id = @id AND row_version = @version
            """);
        cmd.Parameters.AddWithValue("org", stored.Organization.Value);
        cmd.Parameters.AddWithValue("id", stored.Id);
        cmd.Parameters.AddWithValue("version", stored.RowVersion);
        cmd.Parameters.AddWithValue("status", recovery.Status.ToString());
        cmd.Parameters.AddWithValue("open", recovery.IsOpen);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.Add(Nullable("first", NpgsqlDbType.Uuid, recovery.FirstApprover));
        cmd.Parameters.Add(Nullable("first_is_owner", NpgsqlDbType.Boolean, recovery.FirstApprover is null ? null : recovery.FirstApproverIsOwner));
        cmd.Parameters.Add(Nullable("second", NpgsqlDbType.Uuid, recovery.SecondApprover));
        cmd.Parameters.Add(Nullable("approved", NpgsqlDbType.TimestampTz, recovery.ApprovedAt));
        cmd.Parameters.Add(Nullable("expires", NpgsqlDbType.TimestampTz, recovery.InvitationExpiresAt));
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task<List<StoredOwnerRecovery>> ReadAsync(NpgsqlCommand cmd, OrganizationId organization, CancellationToken cancellationToken)
    {
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var items = new List<StoredOwnerRecovery>();
        while (await r.ReadAsync(cancellationToken))
        {
            var recovery = OwnerRecovery.Rehydrate(
                Enum.Parse<OwnerRecoveryStatus>(r.GetString(1)),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3),
                r.GetString(4),
                r.GetGuid(5),
                r.IsDBNull(6) ? null : r.GetGuid(6),
                !r.IsDBNull(7) && r.GetBoolean(7),
                r.IsDBNull(8) ? null : r.GetGuid(8),
                r.GetFieldValue<DateTimeOffset>(9),
                r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10),
                r.IsDBNull(11) ? null : r.GetFieldValue<DateTimeOffset>(11));
            items.Add(new StoredOwnerRecovery(r.GetGuid(0), organization, recovery, r.GetInt32(12), r.GetFieldValue<Guid[]>(13)));
        }

        return items;
    }

    private static NpgsqlParameter Nullable(string name, NpgsqlDbType type, object? value) => new(name, type) { Value = value ?? DBNull.Value };

    private async Task EnterScopeAsync(string reason, CancellationToken cancellationToken)
    {
        if (_scopeEnteredIn == session.TransactionId)
        {
            return;
        }

        await platformScope.EnterAsync(reason, cancellationToken);
        _scopeEnteredIn = session.TransactionId;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
