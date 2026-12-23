using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UnitsGroups.Application;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>Unit invitations in the unit of work of the organization (row-level security).</summary>
public sealed class PostgresUnitInvitationStore(IDbSession session) : IUnitInvitationStore
{
    private const string Open = "accepted_at IS NULL AND revoked_at IS NULL AND expires_at > @now";

    public async Task<int> CountOpenAsync(Guid unitId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT count(*)::int FROM units.unit_invitations WHERE unit_id = @unit AND {Open}", ("unit", unitId), ("now", now));
        return (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<DateTimeOffset?> LatestOpenAsync(Guid unitId, byte[] emailHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT created_at FROM units.unit_invitations WHERE unit_id = @unit AND email_hash = @email AND {Open} ORDER BY created_at DESC LIMIT 1", ("unit", unitId), ("email", emailHash), ("now", now));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? r.GetFieldValue<DateTimeOffset>(0) : null;
    }

    public async Task AddAsync(Guid organizationId, Guid id, Guid unitId, byte[] emailHash, string role, byte[] tokenHash, Guid invitedBy, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using (var forget = Command("DELETE FROM units.unit_invitations WHERE unit_id = @unit AND expires_at < @before", ("unit", unitId), ("before", now.AddDays(-30))))
        {
            await forget.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var replace = Command($"UPDATE units.unit_invitations SET revoked_at = @now WHERE unit_id = @unit AND email_hash = @email AND {Open}", ("unit", unitId), ("email", emailHash), ("now", now)))
        {
            await replace.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = Command(
            "INSERT INTO units.unit_invitations (id, organization_id, unit_id, email_hash, role, token_hash, invited_by, created_at, expires_at) VALUES (@id, @org, @unit, @email, @role, @token, @by, @now, @expires)",
            ("id", id), ("org", organizationId), ("unit", unitId), ("email", emailHash), ("role", role), ("token", tokenHash), ("by", invitedBy), ("now", now), ("expires", expiresAt));
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RevokeAsync(Guid unitId, Guid invitationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"UPDATE units.unit_invitations SET revoked_at = @now WHERE id = @id AND unit_id = @unit AND {Open}", ("id", invitationId), ("unit", unitId), ("now", now));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OpenUnitInvitation?> FindOpenAsync(byte[] tokenHash, DateTimeOffset now, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT id, unit_id, email_hash, role FROM units.unit_invitations WHERE token_hash = @token AND {Open}{(forUpdate ? " FOR UPDATE" : string.Empty)}", ("token", tokenHash), ("now", now));
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new OpenUnitInvitation(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<byte[]>(2), r.GetString(3)) : null;
    }

    public async Task MarkAcceptedAsync(Guid id, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var cmd = Command("UPDATE units.unit_invitations SET accepted_at = @now, accepted_by = @user WHERE id = @id", ("id", id), ("user", userId), ("now", now));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private NpgsqlCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return cmd;
    }
}
