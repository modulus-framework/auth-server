using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Infrastructure;

public sealed class PostgresDeviceStore(IDbSession session) : IDeviceStore
{
    public async Task AddChallengeAsync(
        Guid organization, Guid user, DeviceProofPurpose purpose, Guid id, byte[] nonceHash, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using (var expired = Command("DELETE FROM sessions.device_challenges WHERE organization_id = @o AND user_id = @u AND expires_at <= @now", organization))
        {
            expired.Parameters.AddWithValue("u", user);
            expired.Parameters.AddWithValue("now", now.ToUniversalTime());
            await expired.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = Command(
            "INSERT INTO sessions.device_challenges (id, organization_id, user_id, purpose, nonce_hash, expires_at) VALUES (@id, @o, @u, @p, @n, @exp)", organization);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("u", user);
        insert.Parameters.AddWithValue("p", purpose.ToString());
        insert.Parameters.AddWithValue("n", nonceHash);
        insert.Parameters.AddWithValue("exp", expiresAt.ToUniversalTime());
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TakeChallengeAsync(
        Guid organization, Guid user, DeviceProofPurpose purpose, Guid id, byte[] nonceHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "DELETE FROM sessions.device_challenges WHERE organization_id = @o AND id = @id AND user_id = @u AND purpose = @p AND nonce_hash = @n AND expires_at > @now", organization);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("u", user);
        command.Parameters.AddWithValue("p", purpose.ToString());
        command.Parameters.AddWithValue("n", nonceHash);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task LockPersonAsync(Guid organization, Guid user, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT pg_advisory_xact_lock(hashtextextended('devices:' || @o::text || ':' || @u::text, 0))", organization);
        command.Parameters.AddWithValue("u", user);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DeviceRecord>> ListAsync(Guid organization, Guid user, CancellationToken cancellationToken)
    {
        await using var command = Command(
            """
            SELECT id, state, proof_type, public_key_jwk::text, key_thumbprint, label, requested_at, expires_at, decided_at, last_proof_at
            FROM sessions.device_registrations WHERE organization_id = @o AND user_id = @u
            -- Those that still count come first, so that a long history can never push one past the limit and out of the count.
            ORDER BY (state IN ('Approved', 'Suspended') OR (state = 'Pending' AND expires_at > now())) DESC, requested_at DESC, id DESC LIMIT 100
            """,
            organization);
        command.Parameters.AddWithValue("u", user);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var devices = new List<DeviceRecord>();
        DateTimeOffset? Time(int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);
        while (await reader.ReadAsync(cancellationToken))
        {
            devices.Add(new DeviceRecord(
                reader.GetGuid(0), user, reader.GetString(1), reader.GetString(2), JsonSerializer.Deserialize<DevicePublicKey>(reader.GetString(3), JsonSerializerOptions.Web)!,
                reader.GetString(4), reader.GetString(5), reader.GetFieldValue<DateTimeOffset>(6), Time(7), Time(8), Time(9)));
        }

        return devices;
    }

    public async Task<bool> AddAsync(Guid organization, DeviceRecord device, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        await using var command = Command(
            """
            INSERT INTO sessions.device_registrations (id, organization_id, user_id, state, proof_type, public_key_jwk, key_thumbprint, label, requested_at, expires_at)
            VALUES (@id, @o, @u, @state, @proof, @key::jsonb, @thumbprint, @label, @at, @exp) ON CONFLICT (organization_id, key_thumbprint) DO NOTHING
            """,
            organization);
        command.Parameters.AddWithValue("id", device.Id);
        command.Parameters.AddWithValue("u", device.UserId);
        command.Parameters.AddWithValue("state", device.State);
        command.Parameters.AddWithValue("proof", device.ProofType);
        command.Parameters.AddWithValue("key", JsonSerializer.Serialize(device.PublicKey, JsonSerializerOptions.Web));
        command.Parameters.AddWithValue("thumbprint", device.Thumbprint);
        command.Parameters.AddWithValue("label", device.Label);
        command.Parameters.AddWithValue("at", device.RequestedAt.ToUniversalTime());
        command.Parameters.AddWithValue("exp", device.ExpiresAt!.Value.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task SetStateAsync(Guid organization, Guid device, string state, Guid by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            """
            UPDATE sessions.device_registrations SET state = @state, decided_by = @by, decided_at = @now, expires_at = NULL,
              revoked_at = CASE WHEN @state = 'Revoked' THEN @now ELSE revoked_at END
            WHERE organization_id = @o AND id = @id
            """,
            organization);
        command.Parameters.AddWithValue("id", device);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("by", by);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private NpgsqlCommand Command(string sql, Guid organization)
    {
        var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("o", organization);
        return command;
    }
}
