using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.PlatformBootstrap.Domain;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

/// <summary>PostgreSQL implementation of the platform port. Enters PlatformScope once per unit of work (audited).</summary>
public sealed class PlatformRepository(IDbSession session, PlatformScope platformScope) : IPlatformRepository
{
    private const string AdminColumns = "id, user_ref, role, status, invited_by, row_version, created_at";

    private Guid? _scopeEnteredIn;

    public async Task<SetupState> LockSetupStateAsync(CancellationToken cancellationToken)
    {
        await EnterAsync("platform.setup.lock", cancellationToken);
        await using var cmd = Command("SELECT setup_completed_at, token_hash, token_expires_at FROM platform.setup_state WHERE id = 1 FOR UPDATE");
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The platform.setup_state singleton row is missing; migrations were not applied.");
        }

        return SetupState.Rehydrate(
            r.IsDBNull(0) ? null : r.GetFieldValue<DateTimeOffset>(0),
            r.IsDBNull(1) ? null : r.GetFieldValue<byte[]>(1),
            r.IsDBNull(2) ? null : r.GetFieldValue<DateTimeOffset>(2));
    }

    public async Task SaveSetupStateAsync(SetupState state, Guid? platformOrganizationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        await EnterAsync("platform.setup.save", cancellationToken);
        await using var cmd = Command(
            "UPDATE platform.setup_state SET setup_completed_at = @done, token_hash = @hash, token_expires_at = @expires, platform_organization_id = COALESCE(@org, platform_organization_id) WHERE id = 1");
        cmd.Parameters.AddWithValue("done", (object?)state.CompletedAt ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("hash", NpgsqlTypes.NpgsqlDbType.Bytea) { Value = (object?)state.TokenHash ?? DBNull.Value });
        cmd.Parameters.AddWithValue("expires", (object?)state.TokenExpiresAt ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("org", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)platformOrganizationId ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid?> PlatformOrganizationIdAsync(CancellationToken cancellationToken)
    {
        await EnterAsync("platform.organization.read", cancellationToken);
        await using var cmd = Command("SELECT platform_organization_id FROM platform.setup_state WHERE id = 1");
        return await cmd.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    public async Task AddAdminAsync(PlatformAdmin admin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admin);
        await EnterAsync("platform.admin.add", cancellationToken);
        await using var cmd = Command("INSERT INTO platform.platform_admins (id, user_ref, role, status, invited_by) VALUES (@id, @user, @role, @status, @by)");
        cmd.Parameters.AddWithValue("id", admin.Id);
        cmd.Parameters.AddWithValue("user", admin.UserRef);
        cmd.Parameters.AddWithValue("role", PlatformRoles.ToWire(admin.Role));
        cmd.Parameters.AddWithValue("status", admin.Status.ToString());
        cmd.Parameters.Add(new NpgsqlParameter("by", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)admin.InvitedBy ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PlatformAdmin?> FindAdminAsync(Guid id, CancellationToken cancellationToken)
    {
        await EnterAsync("platform.admin.read", cancellationToken);
        await using var cmd = Command($"SELECT {AdminColumns} FROM platform.platform_admins WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Read(r) : null;
    }

    public async Task<IReadOnlyList<PlatformAdmin>> ListAdminsAsync(int limit, Guid? afterId, CancellationToken cancellationToken)
    {
        await EnterAsync("platform.admin.list", cancellationToken);
        await using var cmd = Command($"SELECT {AdminColumns} FROM platform.platform_admins WHERE (@after::uuid IS NULL OR id > @after::uuid) ORDER BY id LIMIT @limit");
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)afterId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var items = new List<PlatformAdmin>();
        while (await r.ReadAsync(cancellationToken))
        {
            items.Add(Read(r));
        }

        return items;
    }

    public async Task<IReadOnlyList<Guid>> ActiveOwnerUserRefsLockedAsync(CancellationToken cancellationToken)
    {
        await EnterAsync("platform.owners.lock", cancellationToken);
        await using var cmd = Command("SELECT user_ref FROM platform.platform_admins WHERE role = 'platform-owner' AND status = 'Active' FOR UPDATE");
        var owners = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            owners.Add(reader.GetGuid(0));
        }

        return owners;
    }

    public async Task<bool> UpdateAdminAsync(PlatformAdmin admin, int expectedRowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admin);
        await EnterAsync("platform.admin.update", cancellationToken);
        await using var cmd = Command(
            // Leaving Invited erases the address; the CHECK constraint requires it.
            "UPDATE platform.platform_admins SET role = @role, status = @status, invitation_email = CASE WHEN @status = 'Invited' THEN invitation_email END, row_version = row_version + 1, updated_at = now() WHERE id = @id AND row_version = @version");
        cmd.Parameters.AddWithValue("id", admin.Id);
        cmd.Parameters.AddWithValue("role", PlatformRoles.ToWire(admin.Role));
        cmd.Parameters.AddWithValue("status", admin.Status.ToString());
        cmd.Parameters.AddWithValue("version", expectedRowVersion);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> SetInvitationAsync(Guid adminId, string? email, Guid requestId, CancellationToken cancellationToken)
    {
        await EnterAsync("platform.admin.invitation", cancellationToken);
        // The row version is left alone: sending an invitation changes nothing an ETag stands for.
        await using var cmd = Command(
            "UPDATE platform.platform_admins SET invitation_email = COALESCE(@email, invitation_email), invitation_request_id = @request, updated_at = now() "
            + "WHERE id = @id AND status = 'Invited' AND COALESCE(@email, invitation_email) IS NOT NULL");
        cmd.Parameters.Add(new NpgsqlParameter("email", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)email ?? DBNull.Value });
        cmd.Parameters.AddWithValue("request", requestId);
        cmd.Parameters.AddWithValue("id", adminId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static PlatformAdmin Read(NpgsqlDataReader r)
    {
        // The CHECK constraint guarantees a known role; anything else is data corruption and must not be read as a default (owner) role.
        if (!PlatformRoles.TryParse(r.GetString(2), out var role))
        {
            throw new InvalidOperationException("Unknown platform role in storage.");
        }

        return PlatformAdmin.Rehydrate(r.GetGuid(0), r.GetGuid(1), role, Enum.Parse<PlatformAdminStatus>(r.GetString(3)), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetInt32(5), r.GetFieldValue<DateTimeOffset>(6));
    }

    private async Task EnterAsync(string reason, CancellationToken cancellationToken)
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

/// <summary>
/// Lookups that run before a unit of work exists (the platform-caller check), in their own <b>READ ONLY</b> transaction as <c>synvro_platform</c>, like organization resolution
/// (module 001): the database itself refuses any write on this path. The platform organization id never changes after setup, so it is cached once known.
/// </summary>
public sealed class PostgresPlatformDirectory(NpgsqlDataSource dataSource) : IPlatformDirectory, Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource, Synvro.Modules.PlatformBootstrap.Contracts.IPlatformOwnerDirectory
{
    private Guid? _platformOrganization;

    public async Task<IReadOnlyList<Guid>> OwnersAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        if (await PlatformOrganizationIdAsync(cancellationToken) != organizationId)
        {
            return [];
        }

        return await QueryAsync("SELECT array_agg(user_ref) FROM platform.platform_admins WHERE role = 'platform-owner' AND status = 'Active'", null, cancellationToken) as Guid[] ?? [];
    }

    public async Task<Guid?> PlatformOrganizationIdAsync(CancellationToken cancellationToken)
    {
        if (_platformOrganization is { } known)
        {
            return known;
        }

        var value = await QueryAsync("SELECT platform_organization_id FROM platform.setup_state WHERE id = 1", null, cancellationToken);
        if (value is Guid id)
        {
            _platformOrganization = id;
            return id;
        }

        return null;
    }

    public async Task<bool> IsActiveAdminAsync(Guid userRef, CancellationToken cancellationToken) =>
        await QueryAsync("SELECT 1 FROM platform.platform_admins WHERE user_ref = @user AND status = 'Active'", ("user", userRef), cancellationToken) is not null;

    /// <summary>Role of an Active administrator, only when <paramref name="organizationId"/> is the Platform Organization (module 013 authorization).</summary>
    public async Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken)
    {
        if (await PlatformOrganizationIdAsync(cancellationToken) != organizationId)
        {
            return null;
        }

        return await QueryAsync("SELECT role FROM platform.platform_admins WHERE user_ref = @user AND status = 'Active'", ("user", userRef), cancellationToken) as string;
    }

    private async Task<object?> QueryAsync(string sql, (string Name, object Value)? parameter, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", connection, transaction))
        {
            await role.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        if (parameter is { } p)
        {
            cmd.Parameters.AddWithValue(p.Name, p.Value);
        }

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is DBNull ? null : result;
    }
}
