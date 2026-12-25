using Npgsql;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Contracts;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>Key rows as <c>synvro_app</c> with <c>app.organization_id</c> set per transaction, so row-level security limits every statement to one organization.</summary>
public sealed class PostgresKeyStore(NpgsqlDataSource dataSource) : IKeyStore
{
    // The RS256 key is stored under a purpose of its own (migration 0009, so that the previous release never reads it); to everything above the store it is a signing key.
    private const string Purpose = "CASE purpose WHEN 'signing_rsa' THEN 'signing' ELSE purpose END AS purpose";

    private const string Columns = "id, organization_id, kid, algorithm, state, public_jwk::text, vault_ref, created_at, retire_at, " + Purpose + ", wrapped_key";

    private static string StoredPurpose(StoredKey key) => key.Purpose == KeyPurposes.Signing && key.Algorithm == SigningAlgorithms.Rs256 ? "signing_rsa" : key.Purpose;

    public async Task<bool> IsUnderErasureAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT organizations.erasure_started(@organization)");
        command.Parameters.AddWithValue("organization", organizationId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<KeyStateRow>> ListStatesAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // A batch is one transaction and one round trip: the organization setting lasts for exactly the query after it.
        await using var batch = new NpgsqlBatch(connection);
        var scope = new NpgsqlBatchCommand("SELECT set_config('app.organization_id', $1, true)");
        scope.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
        batch.BatchCommands.Add(scope);
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SELECT kid, state, revoked_at IS NOT NULL FROM keys.key_versions ORDER BY kid"));
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        var rows = new List<KeyStateRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new KeyStateRow(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
        }

        return rows;
    }

    public IReadOnlyList<StoredKey> ListPublished(Guid organizationId, string purpose = KeyPurposes.Signing)
    {
        using var connection = dataSource.OpenConnection();
        using var transaction = connection.BeginTransaction();
        Scope(connection, transaction, organizationId);
        using var command = new NpgsqlCommand($"SELECT {Columns} FROM keys.key_versions WHERE (purpose = @purpose OR (@purpose = 'signing' AND purpose = 'signing_rsa')) AND state IN ('Active', 'Retiring') ORDER BY (state = 'Active') DESC, (algorithm = 'ES256') DESC, created_at DESC", connection, transaction);
        command.Parameters.AddWithValue("purpose", purpose);
        using var reader = command.ExecuteReader();
        var keys = new List<StoredKey>();
        while (reader.Read())
        {
            keys.Add(Map(reader));
        }

        return keys;
    }

    public async Task<bool> ActivateAsync(Guid organizationId, StoredKey next, DateTimeOffset retireAt, TimeSpan? onlyIfAgeExceeds, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Scope(connection, transaction, organizationId);
        var changed = await ActivateCoreAsync(connection, transaction, organizationId, next, retireAt, onlyIfAgeExceeds, reason, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public async Task<IReadOnlyList<KeyVersionDto>> ListAllAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Scope(connection, transaction, organizationId);
        await using var command = new NpgsqlCommand("SELECT kid, " + Purpose + ", algorithm, state, activate_at, retire_at, retired_at, created_at, revoked_at, revoked_reason FROM keys.key_versions ORDER BY created_at DESC, id DESC", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<KeyVersionDto>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new KeyVersionDto(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), Nullable(reader, 4), Nullable(reader, 5), Nullable(reader, 6), reader.GetFieldValue<DateTimeOffset>(7), Nullable(reader, 8), reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return list;
    }

    public async Task<IReadOnlyList<PlatformKeyApproval>> ListOpenRequestsAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Scope(connection, transaction, organizationId);
        await using var command = new NpgsqlCommand(
            "SELECT id, organization_id, kid, reason, sign_out_everyone, requested_by, requested_at, expires_at, status, approved_by FROM keys.platform_key_approvals WHERE status = 'Pending' AND expires_at > @now ORDER BY requested_at",
            connection,
            transaction);
        command.Parameters.AddWithValue("now", now);
        var found = new List<PlatformKeyApproval>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new PlatformKeyApproval(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetGuid(5), reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<DateTimeOffset>(7), reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetGuid(9)));
        }

        return found;
    }

    /// <summary>Revokes inside a transaction the caller owns; the replacement (for an Active key) is inserted Active after the old key left that state, so the one-Active index holds.</summary>
    internal static async Task<bool> RevokeCoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, string kid, string reason, StoredKey? replacement, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("key", "keys:" + organizationId.ToString("N"));
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        string? algorithm = null;
        await using (var revoke = new NpgsqlCommand(
            "UPDATE keys.key_versions SET state = 'Revoked', revoked_at = @now, revoked_reason = @reason, updated_at = @now, row_version = row_version + 1 WHERE kid = @kid AND organization_id = @org AND state IN ('Active', 'Retiring') RETURNING algorithm",
            connection,
            transaction))
        {
            revoke.Parameters.AddWithValue("now", now);
            revoke.Parameters.AddWithValue("reason", reason);
            revoke.Parameters.AddWithValue("kid", kid);
            revoke.Parameters.AddWithValue("org", organizationId);
            algorithm = (string?)await revoke.ExecuteScalarAsync(cancellationToken);
        }

        if (algorithm is null)
        {
            return false;
        }

        await EventAsync(connection, transaction, organizationId, kid, "revoked", reason, now, cancellationToken);
        if (replacement is not null)
        {
            await using var insert = new NpgsqlCommand(
                "INSERT INTO keys.key_versions (id, organization_id, kid, purpose, algorithm, state, public_jwk, vault_ref, wrapped_key, activate_at, created_at, updated_at) SELECT @id, @org, @kid, @purpose, @alg, 'Active', @jwk::jsonb, @ref, @wrapped, @now, @now, @now WHERE NOT EXISTS (SELECT 1 FROM keys.key_versions WHERE organization_id = @org AND state = 'Active' AND purpose = @purpose AND algorithm = @alg)",
                connection,
                transaction);
            insert.Parameters.AddWithValue("id", replacement.Id);
            insert.Parameters.AddWithValue("org", organizationId);
            insert.Parameters.AddWithValue("kid", replacement.Kid);
            insert.Parameters.AddWithValue("alg", replacement.Algorithm);
            insert.Parameters.AddWithValue("jwk", replacement.PublicJwk);
            insert.Parameters.AddWithValue("purpose", StoredPurpose(replacement));
            insert.Parameters.Add(new NpgsqlParameter("wrapped", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)replacement.WrappedKey ?? DBNull.Value });
            insert.Parameters.AddWithValue("ref", replacement.VaultRef);
            insert.Parameters.AddWithValue("now", now);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                await EventAsync(connection, transaction, organizationId, replacement.Kid, "generated", "replaces revoked key", now, cancellationToken);
                await EventAsync(connection, transaction, organizationId, replacement.Kid, "activated", "replaces revoked key", now, cancellationToken);
            }
        }

        return true;
    }

    private static DateTimeOffset? Nullable(NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);

    /// <summary>The change itself, on a connection and transaction the caller owns (the store's own, or the command's unit of work); <c>app.organization_id</c> must already be set.</summary>
    internal static async Task<bool> ActivateCoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, StoredKey next, DateTimeOffset retireAt, TimeSpan? onlyIfAgeExceeds, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // One rotation at a time per organization; the unique partial index is the second guard.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("key", "keys:" + organizationId.ToString("N"));
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        DateTimeOffset? activeCreated = null;
        string? activeKid = null;
        await using (var current = new NpgsqlCommand("SELECT kid, created_at FROM keys.key_versions WHERE purpose = @purpose AND algorithm = @alg AND state = 'Active'", connection, transaction))
        {
            current.Parameters.AddWithValue("purpose", StoredPurpose(next));
            current.Parameters.AddWithValue("alg", next.Algorithm);
            await using var reader = await current.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                activeKid = reader.GetString(0);
                activeCreated = reader.GetFieldValue<DateTimeOffset>(1);
            }
        }

        if (activeKid is null && onlyIfAgeExceeds is not null && onlyIfAgeExceeds != TimeSpan.Zero)
        {
            // A scheduled rotation with no key to rotate: the first-key path handles it.
            onlyIfAgeExceeds = null;
        }

        if (activeKid is not null && onlyIfAgeExceeds is null)
        {
            return false; // somebody else already created the first key
        }

        if (activeKid is not null && now - activeCreated!.Value < onlyIfAgeExceeds!.Value)
        {
            return false; // somebody else already rotated
        }

        if (activeKid is not null)
        {
            await using var retire = new NpgsqlCommand("UPDATE keys.key_versions SET state = 'Retiring', retire_at = @retire, updated_at = @now, row_version = row_version + 1 WHERE kid = @kid", connection, transaction);
            retire.Parameters.AddWithValue("retire", retireAt);
            retire.Parameters.AddWithValue("now", now);
            retire.Parameters.AddWithValue("kid", activeKid);
            await retire.ExecuteNonQueryAsync(cancellationToken);
            await EventAsync(connection, transaction, organizationId, activeKid, "retiring", reason, now, cancellationToken);
        }

        await using (var insert = new NpgsqlCommand(
            "INSERT INTO keys.key_versions (id, organization_id, kid, purpose, algorithm, state, public_jwk, vault_ref, wrapped_key, activate_at, created_at, updated_at) VALUES (@id, @org, @kid, @purpose, @alg, 'Active', @jwk::jsonb, @ref, @wrapped, @now, @now, @now)",
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("id", next.Id);
            insert.Parameters.AddWithValue("org", organizationId);
            insert.Parameters.AddWithValue("kid", next.Kid);
            insert.Parameters.AddWithValue("alg", next.Algorithm);
            insert.Parameters.AddWithValue("jwk", next.PublicJwk);
            insert.Parameters.AddWithValue("ref", next.VaultRef);
            insert.Parameters.AddWithValue("purpose", StoredPurpose(next));
            insert.Parameters.Add(new NpgsqlParameter("wrapped", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)next.WrappedKey ?? DBNull.Value });
            insert.Parameters.AddWithValue("now", now);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await EventAsync(connection, transaction, organizationId, next.Kid, "generated", reason, now, cancellationToken);
        await EventAsync(connection, transaction, organizationId, next.Kid, activeKid is null ? "activated" : "rotated", reason, now, cancellationToken);
        return true;
    }

    public async Task<int> RetireExpiredAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Scope(connection, transaction, organizationId);
        var kids = new List<string>();
        await using (var update = new NpgsqlCommand("UPDATE keys.key_versions SET state = 'Retired', retired_at = @now, updated_at = @now, row_version = row_version + 1 WHERE state = 'Retiring' AND retire_at <= @now RETURNING kid", connection, transaction))
        {
            update.Parameters.AddWithValue("now", now);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                kids.Add(reader.GetString(0));
            }
        }

        foreach (var kid in kids)
        {
            await EventAsync(connection, transaction, organizationId, kid, "retired", "overlap ended", now, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return kids.Count;
    }

    private static async Task EventAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, string kid, string name, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("INSERT INTO keys.key_events (id, organization_id, kid, event, reason, at) VALUES (@id, @org, @kid, @event, @reason, @at)", connection, transaction);
        command.Parameters.AddWithValue("id", Guid.CreateVersion7());
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("kid", kid);
        command.Parameters.AddWithValue("event", name);
        command.Parameters.AddWithValue("reason", reason);
        command.Parameters.AddWithValue("at", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Scope(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId)
    {
        using var command = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, transaction);
        command.Parameters.AddWithValue("org", organizationId.ToString());
        command.ExecuteNonQuery();
    }

    private static StoredKey Map(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10));
}

/// <summary>Activation inside the running command's unit of work (<c>IDbSession</c>): organization scope and transaction come from the pipeline, so the audit row commits with the key change.</summary>
public sealed class SessionKeyActivation(Synvro.BuildingBlocks.Infrastructure.Persistence.IDbSession session) : IKeyActivation
{
    public Task<bool> ActivateAsync(StoredKey next, DateTimeOffset retireAt, TimeSpan? onlyIfAgeExceeds, string reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        PostgresKeyStore.ActivateCoreAsync(session.Connection, session.Transaction, next.OrganizationId, next, retireAt, onlyIfAgeExceeds, reason, now, cancellationToken);

    public Task<bool> RevokeAsync(Guid organizationId, string kid, string reason, StoredKey? replacement, DateTimeOffset now, CancellationToken cancellationToken) =>
        PostgresKeyStore.RevokeCoreAsync(session.Connection, session.Transaction, organizationId, kid, reason, replacement, now, cancellationToken);
}

/// <summary>
/// FR-KEY-004, AS-KEY-12: revokes a key of another organization inside the command's unit of work, so the audit records commit with it. Entering the platform scope (audited, ADR-002) makes the rest of
/// the transaction run as <c>synvro_platform</c>, which sees every organization, so each statement names the organization itself; the audit records of the pipeline are written in the same scope.
/// </summary>
public sealed class PlatformKeyRevocation(Synvro.BuildingBlocks.Infrastructure.Persistence.IDbSession session, Synvro.BuildingBlocks.Infrastructure.Persistence.PlatformScope scope) : IPlatformKeyRevocation
{
    public async Task<bool> RevokeAsync(Guid organizationId, string kid, string reason, StoredKey? replacement, Synvro.BuildingBlocks.Application.Events.EventEnvelope securityEvent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(securityEvent);
        await scope.EnterAsync("key revocation of another organization", cancellationToken);

        var revoked = await PostgresKeyStore.RevokeCoreAsync(session.Connection, session.Transaction, organizationId, kid, reason, replacement, now, cancellationToken);
        if (revoked)
        {
            await Synvro.BuildingBlocks.Infrastructure.Persistence.StoreEvents.AppendAsync(session.Connection, session.Transaction, securityEvent.Type, organizationId, securityEvent.Actor, securityEvent.Data, securityEvent.CorrelationId, securityEvent.OccurredAt, cancellationToken);
        }

        return revoked;
    }
}

/// <summary>AS-KEY-21: the audited entry into the platform scope for the tenant key list.</summary>
public sealed class PlatformKeyAccess(Synvro.BuildingBlocks.Infrastructure.Persistence.PlatformScope scope) : IPlatformKeyAccess
{
    public Task EnterAsync(string reason, CancellationToken cancellationToken) => scope.EnterAsync(reason, cancellationToken);
}

/// <summary>The requests to revoke a platform key (FR-KEY-004, AS-KEY-14..17), inside the running command's unit of work (<c>IDbSession</c>): organization scope and transaction come from the pipeline.</summary>
public sealed class SessionPlatformKeyApprovals(Synvro.BuildingBlocks.Infrastructure.Persistence.IDbSession session) : IPlatformKeyApprovals
{
    public async Task<Guid?> RequestAsync(Guid organizationId, string kid, string reason, bool signOutEveryone, Guid requestedBy, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using (var lapse = new NpgsqlCommand("UPDATE keys.platform_key_approvals SET status = 'Expired', row_version = row_version + 1 WHERE organization_id = @org AND kid = @kid AND status = 'Pending' AND expires_at <= @now", session.Connection, session.Transaction))
        {
            lapse.Parameters.AddWithValue("org", organizationId);
            lapse.Parameters.AddWithValue("kid", kid);
            lapse.Parameters.AddWithValue("now", now);
            await lapse.ExecuteNonQueryAsync(cancellationToken);
        }

        var id = Guid.CreateVersion7();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO keys.platform_key_approvals (id, organization_id, kid, reason, sign_out_everyone, requested_by, requested_at, expires_at, status) VALUES (@id, @org, @kid, @reason, @signout, @by, @now, @expires, 'Pending') ON CONFLICT DO NOTHING",
            session.Connection,
            session.Transaction);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("org", organizationId);
        insert.Parameters.AddWithValue("kid", kid);
        insert.Parameters.AddWithValue("reason", reason);
        insert.Parameters.AddWithValue("signout", signOutEveryone);
        insert.Parameters.AddWithValue("by", requestedBy);
        insert.Parameters.AddWithValue("now", now);
        insert.Parameters.AddWithValue("expires", expiresAt);
        return await insert.ExecuteNonQueryAsync(cancellationToken) == 1 ? id : null;
    }

    public async Task<PlatformKeyApproval?> FindAsync(Guid organizationId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, organization_id, kid, reason, sign_out_everyone, requested_by, requested_at, expires_at, status, approved_by FROM keys.platform_key_approvals WHERE organization_id = @org AND id = @id",
            session.Connection,
            session.Transaction);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PlatformKeyApproval(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetGuid(5), reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<DateTimeOffset>(7), reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetGuid(9))
            : null;
    }

    public async Task<bool> CancelAsync(Guid organizationId, Guid id, Guid by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE keys.platform_key_approvals SET status = 'Cancelled', cancelled_by = @by, cancelled_at = @now, row_version = row_version + 1 WHERE organization_id = @org AND id = @id AND status = 'Pending'",
            session.Connection,
            session.Transaction);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("by", by);
        command.Parameters.AddWithValue("now", now);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> ApproveAsync(Guid organizationId, Guid id, Guid approver, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE keys.platform_key_approvals SET status = 'Approved', approved_by = @by, approved_at = @now, row_version = row_version + 1 WHERE organization_id = @org AND id = @id AND status = 'Pending' AND expires_at > @now AND requested_by <> @by",
            session.Connection,
            session.Transaction);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("by", approver);
        command.Parameters.AddWithValue("now", now);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
