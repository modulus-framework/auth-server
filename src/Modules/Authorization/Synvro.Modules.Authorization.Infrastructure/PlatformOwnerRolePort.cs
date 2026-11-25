using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>
/// The one-time grant of first-run setup (FR-PLT-001, AS-PLT-15). It runs in the caller's transaction, so it commits or rolls back with the rest of setup, and it is the only way to get an
/// organization role without <c>role.assign</c>. It can only ever create the <em>first</em> human owner: once another user holds <c>organization-owner</c> it refuses.
/// </summary>
public sealed class PlatformOwnerRolePort(IDbSession session, PlatformScope platformScope, IClock clock, ICurrentActor actor, ICorrelationContext correlation) : IPlatformOwnerRolePort
{
    private const string OrganizationOwner = "organization-owner";

    public async Task GrantAsync(Guid platformOrganizationId, Guid userRef, CancellationToken cancellationToken)
    {
        await platformScope.EnterAsync("authz.platform_setup.owner_role", cancellationToken);
        await using (var others = Command("SELECT EXISTS (SELECT 1 FROM authz.role_assignments WHERE organization_id = @org AND role_ref = @role AND subject_type = 'user' AND subject_id <> @user)"))
        {
            others.Parameters.AddWithValue("org", platformOrganizationId);
            others.Parameters.AddWithValue("role", OrganizationOwner);
            others.Parameters.AddWithValue("user", userRef);
            if ((bool)(await others.ExecuteScalarAsync(cancellationToken))!)
            {
                throw new InvalidOperationException("The organization already has an owner; the setup grant cannot add another.");
            }
        }

        await using (var insert = Command("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'user', @user, @role, @user) ON CONFLICT DO NOTHING"))
        {
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("org", platformOrganizationId);
            insert.Parameters.AddWithValue("user", userRef);
            insert.Parameters.AddWithValue("role", OrganizationOwner);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return; // already granted
            }
        }

        // One record for both roles of the first owner; the platform role itself is the row module 002 writes in this same transaction.
        await using var audit = Command("INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, 'audit.recorded', @payload::jsonb, @cid, @at)");
        audit.Parameters.AddWithValue("id", Guid.CreateVersion7());
        audit.Parameters.AddWithValue("org", platformOrganizationId);
        audit.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new { action = "platform.setup.owner_roles", actor = actor.Actor, target = new { Type = "user", Id = userRef }, roles = new[] { "platform-owner", OrganizationOwner } }));
        audit.Parameters.AddWithValue("cid", correlation.Id);
        audit.Parameters.AddWithValue("at", clock.UtcNow);
        await audit.ExecuteNonQueryAsync(cancellationToken);
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
