using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure;

/// <summary>
/// PostgreSQL implementation of the organization port. The tenant-root tables are platform-scope, so the first call in a unit of work enters
/// <see cref="PlatformScope"/> (audited); the application role has no privilege on these tables otherwise (data-model.md, ADR-002).
/// </summary>
public sealed class OrganizationRepository(IDbSession session, PlatformScope platformScope) : IOrganizationRepository
{
    private Guid? _scopeEnteredIn;

    public async Task<IReadOnlySet<string>> ReservedSlugsAsync(CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.reserved_slugs.read", cancellationToken);
        await using var cmd = Command("SELECT slug FROM organizations.reserved_slugs WHERE reserved_until IS NULL OR reserved_until > now()");
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            slugs.Add(reader.GetString(0));
        }

        return slugs;
    }

    public async Task<bool> SlugExistsAsync(string slug, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.slug.check", cancellationToken);
        await using var cmd = Command(
            "SELECT EXISTS (SELECT 1 FROM organizations.organizations WHERE lower(slug) = lower(@slug)) OR EXISTS (SELECT 1 FROM organizations.organization_tombstones WHERE lower(slug) = lower(@slug) AND slug_reserved_until > now())");
        cmd.Parameters.AddWithValue("slug", slug);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> HostnameExistsAsync(string hostname, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.hostname.check", cancellationToken);
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM organizations.organization_domains WHERE hostname = @host)");
        cmd.Parameters.AddWithValue("host", hostname);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task AddAsync(Organization organization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organization);
        await EnterScopeAsync("organization.create", cancellationToken);
        await using (var cmd = Command(
            """
            INSERT INTO organizations.organizations
              (id, slug, name, status, primary_hostname, issuer, settings_version, status_reason, pending_deletion_at, delete_after, created_by, created_at, updated_at)
            VALUES (@id, @slug, @name, @status, @host, @issuer, @settings_version, @reason, @pending, @after, @created_by, @created, @updated)
            """))
        {
            cmd.Parameters.AddWithValue("id", organization.Id.Value);
            cmd.Parameters.AddWithValue("slug", organization.Slug.Value);
            cmd.Parameters.AddWithValue("name", organization.Name);
            cmd.Parameters.AddWithValue("status", organization.Status.ToString());
            cmd.Parameters.AddWithValue("host", organization.PrimaryHostname.Value);
            cmd.Parameters.AddWithValue("issuer", organization.Issuer.ToString());
            cmd.Parameters.AddWithValue("settings_version", organization.SettingsVersion);
            cmd.Parameters.AddWithValue("reason", (object?)organization.StatusReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("pending", (object?)organization.PendingDeletionAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("after", (object?)organization.DeleteAfter ?? DBNull.Value);
            cmd.Parameters.AddWithValue("created_by", (object?)organization.CreatedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("created", organization.CreatedAt);
            cmd.Parameters.AddWithValue("updated", organization.UpdatedAt);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var domain = Command("INSERT INTO organizations.organization_domains (id, organization_id, hostname, kind) VALUES (@id, @org, @host, 'primary')"))
        {
            domain.Parameters.AddWithValue("id", Guid.CreateVersion7());
            domain.Parameters.AddWithValue("org", organization.Id.Value);
            domain.Parameters.AddWithValue("host", organization.PrimaryHostname.Value);
            await domain.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var step in ProvisioningPlan.All)
        {
            var done = ProvisioningPlan.CompletedAtCreation.Contains(step);
            await using var run = Command(
                "INSERT INTO organizations.provisioning_runs (id, organization_id, step, state, started_at, completed_at) VALUES (@id, @org, @step, @state, @at, @completed)");
            run.Parameters.AddWithValue("id", Guid.CreateVersion7());
            run.Parameters.AddWithValue("org", organization.Id.Value);
            run.Parameters.AddWithValue("step", step);
            run.Parameters.AddWithValue("state", done ? "Done" : "Pending");
            run.Parameters.AddWithValue("at", organization.CreatedAt);
            run.Parameters.AddWithValue("completed", done ? organization.CreatedAt : DBNull.Value);
            await run.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task AddOwnerInvitationAsync(OrganizationId id, string email, Guid requestId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.owner_invitation.add", cancellationToken);
        await using var cmd = Command("INSERT INTO organizations.owner_invitations (organization_id, email, request_id, created_at, updated_at) VALUES (@org, @email, @request, @now, @now)");
        cmd.Parameters.AddWithValue("org", id.Value);
        cmd.Parameters.AddWithValue("email", email);
        cmd.Parameters.AddWithValue("request", requestId);
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OwnerInvitationState?> LockOwnerInvitationAsync(OrganizationId id, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.owner_invitation.change", cancellationToken);
        await using var cmd = Command("SELECT request_id, email, accepted_at IS NOT NULL FROM organizations.owner_invitations WHERE organization_id = @org FOR UPDATE");
        cmd.Parameters.AddWithValue("org", id.Value);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new OwnerInvitationState(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetBoolean(2)) : null;
    }

    public async Task RenewOwnerInvitationAsync(OrganizationId id, string? newEmail, Guid requestId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.owner_invitation.change", cancellationToken);
        await using var cmd = Command("UPDATE organizations.owner_invitations SET email = COALESCE(@email, email), request_id = @request, updated_at = @now WHERE organization_id = @org AND accepted_at IS NULL");
        cmd.Parameters.AddWithValue("org", id.Value);
        cmd.Parameters.Add(new NpgsqlParameter("email", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)newEmail ?? DBNull.Value });
        cmd.Parameters.AddWithValue("request", requestId);
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string Columns =
        "id, name, slug, primary_hostname, status, status_reason, pending_deletion_at, delete_after, settings_version, created_by, created_at, updated_at, row_version, legal_hold_reason, erasure_started_at";

    public Task<Organization?> FindAsync(OrganizationId id, CancellationToken cancellationToken) => ReadOneAsync(id, string.Empty, cancellationToken);

    public Task<Organization?> LockAsync(OrganizationId id, CancellationToken cancellationToken) => ReadOneAsync(id, " FOR UPDATE", cancellationToken);

    private async Task<Organization?> ReadOneAsync(OrganizationId id, string locking, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.read", cancellationToken);
        await using var cmd = Command($"SELECT {Columns} FROM organizations.organizations WHERE id = @id{locking}");
        cmd.Parameters.AddWithValue("id", id.Value);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Read(r) : null;
    }

    private static Organization Read(NpgsqlDataReader r) =>
        Organization.Rehydrate(
            new OrganizationId(r.GetGuid(0)),
            r.GetString(1),
            r.GetString(2),
            r.GetString(3),
            Enum.Parse<OrganizationStatus>(r.GetString(4)),
            r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6),
            r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7),
            r.GetInt32(8),
            r.IsDBNull(9) ? null : r.GetGuid(9),
            r.GetFieldValue<DateTimeOffset>(10),
            r.GetFieldValue<DateTimeOffset>(11),
            r.GetInt32(12),
            r.IsDBNull(13) ? null : r.GetString(13),
            r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14));

    public async Task UpdateLegalHoldAsync(Organization organization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organization);
        await EnterScopeAsync("organization.erasure.update", cancellationToken);
        await using var cmd = Command(
            "UPDATE organizations.organizations SET legal_hold_reason = @hold, updated_at = @updated, row_version = row_version + 1 WHERE id = @id");
        cmd.Parameters.AddWithValue("id", organization.Id.Value);
        cmd.Parameters.Add(new NpgsqlParameter("hold", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)organization.LegalHoldReason ?? DBNull.Value });
        cmd.Parameters.AddWithValue("updated", organization.UpdatedAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Organization>> ListAsync(int limit, Guid? afterId, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.list", cancellationToken);
        await using var cmd = Command($"SELECT {Columns} FROM organizations.organizations WHERE (@after::uuid IS NULL OR id > @after::uuid) ORDER BY id LIMIT @limit");
        cmd.Parameters.AddWithValue("after", (object?)afterId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("limit", limit);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var items = new List<Organization>();
        while (await r.ReadAsync(cancellationToken))
        {
            items.Add(Read(r));
        }

        return items;
    }

    public async Task<bool> UpdateNameAsync(OrganizationId id, string name, int expectedRowVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.rename", cancellationToken);
        await using var cmd = Command("UPDATE organizations.organizations SET name = @name, row_version = row_version + 1, updated_at = @now WHERE id = @id AND row_version = @version");
        cmd.Parameters.AddWithValue("id", id.Value);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("version", expectedRowVersion);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task UpdateStatusAsync(Organization organization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organization);
        await EnterScopeAsync("organization.status.update", cancellationToken);
        await using var cmd = Command(
            "UPDATE organizations.organizations SET status = @status, status_reason = @reason, pending_deletion_at = @pending, delete_after = @after, updated_at = @updated, row_version = row_version + 1 WHERE id = @id");
        cmd.Parameters.AddWithValue("id", organization.Id.Value);
        cmd.Parameters.AddWithValue("status", organization.Status.ToString());
        cmd.Parameters.AddWithValue("reason", (object?)organization.StatusReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("pending", (object?)organization.PendingDeletionAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("after", (object?)organization.DeleteAfter ?? DBNull.Value);
        cmd.Parameters.AddWithValue("updated", organization.UpdatedAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> RecentHoldReleasesAsync(CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.erasure.releases", cancellationToken);
        await using var cmd = Command("SELECT count(*)::int FROM organizations.organizations WHERE legal_hold_released_at > now() - interval '7 days'");
        return (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<ErasureCandidate>> ErasureCandidatesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.erasure.list", cancellationToken);
        await using var cmd = Command(
            """
            SELECT id, erasure_started_at, legal_hold_reason IS NOT NULL OR coalesce(legal_hold_released_at > now() - interval '7 days', false) FROM organizations.organizations
            WHERE status = 'PendingDeletion' AND (delete_after <= @now OR erasure_started_at IS NOT NULL) AND slug <> @platform ORDER BY delete_after, id
            """);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("platform", Application.Create.OrganizationCreator.PlatformSlug);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var candidates = new List<ErasureCandidate>();
        while (await reader.ReadAsync(cancellationToken))
        {
            candidates.Add(new ErasureCandidate(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1), reader.GetBoolean(2)));
        }

        return candidates;
    }

    public async Task DeleteWithTombstoneAsync(Organization organization, DateTimeOffset slugReservedUntil, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organization);
        await EnterScopeAsync("organization.purge", cancellationToken);
        await using (var tombstone = Command(
            """
            INSERT INTO organizations.organization_tombstones (organization_id, slug, hostnames, deleted_at, slug_reserved_until)
            SELECT id, slug, COALESCE((SELECT array_agg(hostname) FROM organizations.organization_domains d WHERE d.organization_id = o.id), ARRAY[]::text[]), @now, @until
            FROM organizations.organizations o WHERE o.id = @id
            """))
        {
            tombstone.Parameters.AddWithValue("id", organization.Id.Value);
            tombstone.Parameters.AddWithValue("now", organization.UpdatedAt);
            tombstone.Parameters.AddWithValue("until", slugReservedUntil);
            await tombstone.ExecuteNonQueryAsync(cancellationToken);
        }

        await RemoveRowsAsync(organization, cancellationToken);
    }

    public async Task DiscardAsync(Organization organization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organization);
        await EnterScopeAsync("organization.provisioning.compensate", cancellationToken);
        await RemoveRowsAsync(organization, cancellationToken);
    }

    public async Task<IReadOnlyList<ProvisioningStep>> GetProvisioningStepsAsync(OrganizationId id, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.provisioning.read", cancellationToken);
        await using var cmd = Command("SELECT step, state, attempts FROM organizations.provisioning_runs WHERE organization_id = @id");
        cmd.Parameters.AddWithValue("id", id.Value);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var steps = new List<ProvisioningStep>();
        while (await reader.ReadAsync(cancellationToken))
        {
            steps.Add(new ProvisioningStep(reader.GetString(0), Enum.Parse<ProvisioningStepState>(reader.GetString(1)), reader.GetInt32(2)));
        }

        return steps;
    }

    public async Task SetProvisioningStepAsync(OrganizationId id, string step, ProvisioningStepState state, string? error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.provisioning.update", cancellationToken);
        await using var cmd = Command(
            """
            UPDATE organizations.provisioning_runs
            SET state = @state,
                attempts = attempts + CASE WHEN @state = 'Failed' THEN 1 ELSE 0 END,
                last_error = @error,
                completed_at = CASE WHEN @state = 'Done' THEN @now ELSE completed_at END
            WHERE organization_id = @id AND step = @step
            """);
        cmd.Parameters.AddWithValue("id", id.Value);
        cmd.Parameters.AddWithValue("step", step);
        cmd.Parameters.AddWithValue("state", state.ToString());
        cmd.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StoredSettings?> GetSettingsAsync(OrganizationId id, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.settings.read", cancellationToken);
        await using var cmd = Command("SELECT settings_jsonb::text, row_version FROM organizations.organizations WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id.Value);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new StoredSettings(reader.GetString(0), reader.GetInt32(1)) : null;
    }

    public async Task<bool> UpdateSettingsAsync(OrganizationId id, string json, int expectedRowVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.settings.update", cancellationToken);
        await using var cmd = Command(
            "UPDATE organizations.organizations SET settings_jsonb = @json::jsonb, settings_version = @schema, row_version = row_version + 1, updated_at = @now WHERE id = @id AND row_version = @version");
        cmd.Parameters.AddWithValue("id", id.Value);
        cmd.Parameters.AddWithValue("json", json);
        cmd.Parameters.AddWithValue("schema", SettingsDocument.SchemaVersion);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("version", expectedRowVersion);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<ReservedSlugDto>> ListReservedSlugsAsync(CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.reserved_slugs.list", cancellationToken);
        await using var cmd = Command("SELECT slug, reason, reserved_until FROM organizations.reserved_slugs ORDER BY slug");
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var items = new List<ReservedSlugDto>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new ReservedSlugDto(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return items;
    }

    public async Task LockReservedSlugsAsync(CancellationToken cancellationToken)
    {
        await EnterScopeAsync("organization.reserved_slugs.replace", cancellationToken);
        await using var cmd = Command("SELECT pg_advisory_xact_lock(hashtextextended('organizations.reserved_slugs', 0))");
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ReplaceReservedSlugsAsync(IReadOnlyList<ReservedSlugDto> slugs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slugs);
        await EnterScopeAsync("organization.reserved_slugs.replace", cancellationToken);
        await using (var delete = Command("DELETE FROM organizations.reserved_slugs WHERE NOT (slug = ANY(@keep))"))
        {
            delete.Parameters.AddWithValue("keep", slugs.Select(s => s.Slug).ToArray());
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var entry in slugs)
        {
            await using var upsert = Command(
                "INSERT INTO organizations.reserved_slugs (slug, reason, reserved_until) VALUES (@slug, @reason, @until) ON CONFLICT (slug) DO UPDATE SET reason = EXCLUDED.reason, reserved_until = EXCLUDED.reserved_until");
            upsert.Parameters.AddWithValue("slug", entry.Slug);
            upsert.Parameters.AddWithValue("reason", entry.Reason);
            upsert.Parameters.AddWithValue("until", (object?)entry.ReservedUntil ?? DBNull.Value);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task RemoveRowsAsync(Organization organization, CancellationToken cancellationToken)
    {
        foreach (var table in new[] { "erasure_steps", "owner_recoveries", "owner_invitations", "provisioning_runs", "organization_domains" })
        {
            await using var delete = Command($"DELETE FROM organizations.{table} WHERE organization_id = @id");
            delete.Parameters.AddWithValue("id", organization.Id.Value);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var org = Command("DELETE FROM organizations.organizations WHERE id = @id");
        org.Parameters.AddWithValue("id", organization.Id.Value);
        await org.ExecuteNonQueryAsync(cancellationToken);
    }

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
