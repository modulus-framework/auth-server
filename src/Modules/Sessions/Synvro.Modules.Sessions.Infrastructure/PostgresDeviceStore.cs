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

    public async Task AddApprovalChallengeAsync(
        Guid organization, Guid id, Guid user, Guid approver, Guid target, string nonce, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using (var expired = Command("DELETE FROM sessions.device_challenges WHERE organization_id = @o AND user_id = @u AND expires_at <= @now", organization))
        {
            expired.Parameters.AddWithValue("u", user);
            expired.Parameters.AddWithValue("now", now.ToUniversalTime());
            await expired.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = Command(
            "INSERT INTO sessions.device_challenges (id, organization_id, user_id, purpose, nonce_hash, expires_at, nonce, approver_device_id, target_device_id) VALUES (@id, @o, @u, 'Approve', @n, @exp, @nonce, @a, @t)",
            organization);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("u", user);
        insert.Parameters.AddWithValue("n", System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(nonce)));
        insert.Parameters.AddWithValue("exp", expiresAt.ToUniversalTime());
        insert.Parameters.AddWithValue("nonce", nonce);
        insert.Parameters.AddWithValue("a", approver);
        insert.Parameters.AddWithValue("t", target);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> TakeApprovalChallengeAsync(Guid organization, Guid user, Guid id, Guid approver, Guid target, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "DELETE FROM sessions.device_challenges WHERE organization_id = @o AND id = @id AND user_id = @u AND purpose = 'Approve' AND approver_device_id = @a AND target_device_id = @t AND expires_at > @now RETURNING nonce",
            organization);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("u", user);
        command.Parameters.AddWithValue("a", approver);
        command.Parameters.AddWithValue("t", target);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteScalarAsync(cancellationToken) as string;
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

    public async Task<(IReadOnlySet<Guid> Approved, IReadOnlySet<Guid> Pending)> HoldersAsync(Guid organization, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            """
            SELECT DISTINCT user_id, state FROM sessions.device_registrations
            WHERE organization_id = @o AND (state = 'Approved' OR (state = 'Pending' AND expires_at > @now))
            """,
            organization);
        command.Parameters.AddWithValue("now", now);
        var approved = new HashSet<Guid>();
        var pending = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            (reader.GetString(1) == DeviceStates.Approved ? approved : pending).Add(reader.GetGuid(0));
        }

        return (approved, pending);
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

    public async Task MarkProvenAsync(Guid organization, Guid device, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command("UPDATE sessions.device_registrations SET last_proof_at = @now WHERE organization_id = @o AND id = @id", organization);
        command.Parameters.AddWithValue("id", device);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddEnrollmentCodeAsync(
        Guid organization, Guid id, Guid user, byte[] codeHash, Guid issuedBy, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using (var expired = Command("DELETE FROM sessions.device_enrollment_codes WHERE organization_id = @o AND user_id = @u AND used_at IS NULL AND expires_at <= @now", organization))
        {
            expired.Parameters.AddWithValue("u", user);
            expired.Parameters.AddWithValue("now", now.ToUniversalTime());
            await expired.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = Command(
            "INSERT INTO sessions.device_enrollment_codes (id, organization_id, user_id, code_hash, issued_by, issued_at, expires_at) VALUES (@id, @o, @u, @h, @by, @at, @exp)", organization);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("u", user);
        insert.Parameters.AddWithValue("h", codeHash);
        insert.Parameters.AddWithValue("by", issuedBy);
        insert.Parameters.AddWithValue("at", now.ToUniversalTime());
        insert.Parameters.AddWithValue("exp", expiresAt.ToUniversalTime());
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TakeEnrollmentCodeAsync(Guid organization, Guid user, byte[] codeHash, Guid device, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "UPDATE sessions.device_enrollment_codes SET used_at = @now, device_id = @device WHERE organization_id = @o AND user_id = @u AND code_hash = @h AND used_at IS NULL AND expires_at > @now",
            organization);
        command.Parameters.AddWithValue("u", user);
        command.Parameters.AddWithValue("h", codeHash);
        command.Parameters.AddWithValue("device", device);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<Guid>> EndSessionsAsync(Guid organization, Guid device, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command("UPDATE sessions.sessions SET revoked_at = @now WHERE organization_id = @o AND device_id = @id AND revoked_at IS NULL RETURNING id", organization);
        command.Parameters.AddWithValue("id", device);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ended = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            ended.Add(reader.GetGuid(0));
        }

        return ended;
    }

    public async Task<DevicePolicyDto> GetPolicyAsync(Guid organization, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "SELECT mode, approval_mode, max_devices_per_user, reason, row_version FROM sessions.device_policies WHERE organization_id = @o AND scope_type = 'organization'", organization);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetString(0), reader.GetString(1), reader.GetInt16(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4))
            : new("off", "admin", 3, null, 0);
    }

    public async Task<bool> SavePolicyAsync(Guid organization, DevicePolicyDto policy, int version, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        await using var command = Command(
            version == 0
                ? """
                  INSERT INTO sessions.device_policies (organization_id, scope_type, mode, approval_mode, max_devices_per_user, reason, row_version, updated_at)
                  VALUES (@o, 'organization', @mode, @approval, @max, @reason, 1, @now) ON CONFLICT (organization_id, scope_type, scope_id) DO NOTHING
                  """
                : """
                  UPDATE sessions.device_policies SET mode = @mode, approval_mode = @approval, max_devices_per_user = @max, reason = @reason, row_version = row_version + 1, updated_at = @now
                  WHERE organization_id = @o AND scope_type = 'organization' AND row_version = @version
                  """,
            organization);
        command.Parameters.AddWithValue("mode", policy.Mode);
        command.Parameters.AddWithValue("approval", policy.ApprovalMode);
        command.Parameters.AddWithValue("max", (short)policy.MaxDevicesPerUser);
        command.Parameters.AddWithValue("reason", (object?)policy.Reason ?? DBNull.Value);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("version", version);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task AddSignInAsync(Guid organization, PendingSignIn signIn, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        await using (var expired = Command("DELETE FROM sessions.device_sign_ins WHERE organization_id = @o AND user_id = @u AND expires_at <= @now", organization))
        {
            expired.Parameters.AddWithValue("u", signIn.UserId);
            expired.Parameters.AddWithValue("now", now.ToUniversalTime());
            await expired.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = Command(
            "INSERT INTO sessions.device_sign_ins (id, organization_id, user_id, secret_hash, amr, expires_at) VALUES (@id, @o, @u, @secret, @amr, @exp)", organization);
        insert.Parameters.AddWithValue("id", signIn.Id);
        insert.Parameters.AddWithValue("u", signIn.UserId);
        insert.Parameters.AddWithValue("secret", signIn.SecretHash);
        insert.Parameters.AddWithValue("amr", signIn.Amr.ToArray());
        insert.Parameters.AddWithValue("exp", signIn.ExpiresAt.ToUniversalTime());
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PendingSignIn?> FindSignInAsync(Guid organization, Guid id, byte[] secretHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "SELECT user_id, amr, expires_at FROM sessions.device_sign_ins WHERE organization_id = @o AND id = @id AND secret_hash = @secret AND expires_at > @now", organization);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("secret", secretHash);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(id, reader.GetGuid(0), secretHash, reader.GetFieldValue<string[]>(1), reader.GetFieldValue<DateTimeOffset>(2))
            : null;
    }

    public async Task SetNonceAsync(Guid organization, Guid id, byte[] nonceHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command("UPDATE sessions.device_sign_ins SET nonce_hash = @n, challenged_at = @now WHERE organization_id = @o AND id = @id", organization);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("n", nonceHash);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DateTimeOffset?> TakeNonceAsync(Guid organization, Guid id, byte[] nonceHash, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "UPDATE sessions.device_sign_ins SET nonce_hash = NULL WHERE organization_id = @o AND id = @id AND nonce_hash = @n RETURNING challenged_at", organization);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("n", nonceHash);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? reader.GetFieldValue<DateTimeOffset>(0) : null;
    }

    public async Task<bool> RemoveSignInAsync(Guid organization, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command("DELETE FROM sessions.device_sign_ins WHERE organization_id = @o AND id = @id", organization);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private NpgsqlCommand Command(string sql, Guid organization)
    {
        var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("o", organization);
        return command;
    }
}
