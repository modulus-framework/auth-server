using Npgsql;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Module 013 on a real database: the role reader only ever sees the current organization (Constitution I, FR-AZ-001/002).</summary>
[Collection("postgres")]
public class AuthorizationIntegrationTests(PostgresFixture pg)
{
    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var cmd = pg.Migrator.CreateCommand(sql);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("Category", "Isolation")]
    public async Task Role_assignments_of_another_organization_are_never_visible()
    {
        Guid orgA = Guid.CreateVersion7(), orgB = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        foreach (var (org, role) in new[] { (orgA, "auditor"), (orgB, "organization-owner") })
        {
            await ExecAsync(
                "INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'user', @user, @role, @by)",
                ("id", Guid.CreateVersion7()), ("org", org), ("user", user), ("role", role), ("by", user));
        }

        var reader = new PostgresRoleReader(pg.App);
        var actor = new EventActor("user", user);

        Assert.Equal(["auditor"], await reader.RoleIdsAsync(orgA, actor, default));
        Assert.Equal(["organization-owner"], await reader.RoleIdsAsync(orgB, actor, default));
        Assert.Empty(await reader.RoleIdsAsync(Guid.CreateVersion7(), actor, default));
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("Category", "Isolation")]
    public async Task Custom_roles_are_listed_with_their_permissions_and_parent_per_organization()
    {
        Guid orgA = Guid.CreateVersion7(), orgB = Guid.CreateVersion7(), parent = Guid.CreateVersion7(), child = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO authz.roles (id, organization_id, name) VALUES (@id, @org, 'base'), (@o, @orgb, 'other')", ("id", parent), ("org", orgA), ("o", other), ("orgb", orgB));
        await ExecAsync("INSERT INTO authz.roles (id, organization_id, name, parent_role_id) VALUES (@id, @org, 'help', @p)", ("id", child), ("org", orgA), ("p", parent));
        await ExecAsync("INSERT INTO authz.role_permissions (role_id, organization_id, permission_key) VALUES (@r, @org, 'user.unlock'), (@r, @org, 'user.read')", ("r", child), ("org", orgA));

        var roles = await new PostgresRoleReader(pg.App).ListAsync(orgA, default);

        Assert.Equal(2, roles.Count);
        var help = roles.Single(r => r.Id == child.ToString());
        Assert.Equal(parent.ToString(), help.ParentId);
        Assert.Equal(["user.read", "user.unlock"], help.Permissions.Order());
        Assert.DoesNotContain(roles, r => r.Id == other.ToString());
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("Category", "Isolation")]
    public async Task Without_organization_context_the_application_role_sees_no_rows_and_cannot_write()
    {
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var read = new NpgsqlCommand("SELECT count(*) FROM authz.role_assignments", connection);
        Assert.Equal(0L, await read.ExecuteScalarAsync());

        await using var write = new NpgsqlCommand(
            "INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (gen_random_uuid(), gen_random_uuid(), 'user', gen_random_uuid(), 'auditor', gen_random_uuid())", connection);
        await Assert.ThrowsAsync<PostgresException>(() => write.ExecuteNonQueryAsync());
    }
}
