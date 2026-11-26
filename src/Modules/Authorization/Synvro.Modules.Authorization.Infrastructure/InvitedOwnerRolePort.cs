using Synvro.BuildingBlocks.Infrastructure.Persistence;
using System.Data.Common;
using System.Text.Json;
using Npgsql;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <inheritdoc cref="IInvitedOwnerRolePort"/>
public sealed class InvitedOwnerRolePort : IInvitedOwnerRolePort
{
    private const string OrganizationOwner = "organization-owner";

    public async Task<bool> TryGrantAsync(DbTransaction transaction, Guid organizationId, Guid userId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = (NpgsqlConnection)transaction.Connection!;
        var current = (NpgsqlTransaction)transaction;
        await using (var others = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM authz.role_assignments WHERE organization_id = @org AND role_ref = @role AND subject_type = 'user' AND subject_id <> @user)", connection, current))
        {
            others.Parameters.AddWithValue("org", organizationId);
            others.Parameters.AddWithValue("role", OrganizationOwner);
            others.Parameters.AddWithValue("user", userId);
            if ((bool)(await others.ExecuteScalarAsync(cancellationToken))!)
            {
                return false;
            }
        }

        await using (var insert = new NpgsqlCommand("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'user', @user, @role, @user) ON CONFLICT DO NOTHING", connection, current))
        {
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("org", organizationId);
            insert.Parameters.AddWithValue("user", userId);
            insert.Parameters.AddWithValue("role", OrganizationOwner);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditOutbox.InsertAsync(connection, current, AuditOutbox.Recorded, organizationId,
            JsonSerializer.Serialize(new { action = "organization.owner.accept", actor = new { Type = "user", Id = userId }, target = new { Type = "user", Id = userId }, roles = new[] { OrganizationOwner } }), correlationId, now, cancellationToken);
        return true;
    }
}
