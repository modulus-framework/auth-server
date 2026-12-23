using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Application;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.UnitsGroups.Application;
using Synvro.Modules.UnitsGroups.Infrastructure;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Roles of groups on a real database with the real RBAC authorizer (FR-ORG-004, AS-ORG-06, AB-14): a member of a group, or of a group inside it, holds the group's roles from the
/// next decision on, and every change that gives or takes a role that way needs what assigning the role directly needs.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class GroupRoleTests(PostgresFixture pg)
{
    private sealed class StepUp : IStepUpVerifier
    {
        public bool Satisfied { get; set; } = true;

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(Satisfied);
    }

    private sealed class Actor : ICurrentActor
    {
        public Guid Id { get; set; }

        EventActor ICurrentActor.Actor => new("user", Id);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-group-roles";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed class Everyone : IUserDirectory
    {
        public Task<bool> ExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class World : IAsyncDisposable
    {
        public required ServiceProvider Services { get; init; }

        public required Actor Actor { get; init; }

        public required StepUp StepUp { get; init; }

        public required PostgresFixture Pg { get; init; }

        public Guid Org { get; } = Guid.CreateVersion7();

        public Guid Owner { get; } = Guid.CreateVersion7();

        public ValueTask DisposeAsync() => Services.DisposeAsync();

        public async Task<Guid> PersonAsync(string? role = null)
        {
            var user = Guid.CreateVersion7();
            if (role is not null)
            {
                await ExecuteAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @o, 'user', @u, @r, @u)", ("id", Guid.CreateVersion7()), ("o", Org), ("u", user), ("r", role));
            }

            return user;
        }

        private async Task ExecuteAsync(string sql, params (string, object)[] ps)
        {
            await using var c = await Pg.Migrator.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand(sql, c);
            foreach (var (n, v) in ps)
            {
                cmd.Parameters.AddWithValue(n, v);
            }

            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<long> CountAsync(string sql, params (string, object)[] ps)
        {
            await using var c = await Pg.Migrator.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand(sql, c);
            foreach (var (n, v) in ps)
            {
                cmd.Parameters.AddWithValue(n, v);
            }

            return (long)(await cmd.ExecuteScalarAsync())!;
        }

        public async Task<Result<T>> As<T>(Guid actor, ICommand<T> command, Guid? organization = null)
        {
            Actor.Id = actor;
            await using var scope = Scope(organization ?? Org);
            return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
        }

        public async Task<T> Ok<T>(Guid actor, ICommand<T> command)
        {
            var result = await As(actor, command);
            Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : string.Empty);
            return result.Value;
        }

        public AsyncServiceScope Scope(Guid organization)
        {
            var scope = Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "x", new Uri("https://x.auth.localhost/")));
            return scope;
        }

        public async Task<IReadOnlyList<string>> RolesOfAsync(Guid user, Guid? organization = null) =>
            await Services.GetRequiredService<ISubjectRoleDirectory>().RoleIdsAsync(organization ?? Org, new EventActor("user", user), default);

        public async Task<GroupDto> GroupAsync(string name, Guid? parent = null) => await Ok(Owner, new CreateGroupCommand(null, parent, name));

        /// <summary>The roles of the group as the owner sets them, from the version they are at now.</summary>
        public Task<Result<GroupRolesDto>> SetRolesAsync(Guid actor, Guid group, params string[] roles) => SetRolesFromAsync(actor, group, null, roles);

        public async Task<Result<GroupRolesDto>> SetRolesFromAsync(Guid actor, Guid group, string? etag, params string[] roles)
        {
            if (etag is null)
            {
                Actor.Id = Owner;
                await using var scope = Scope(Org);
                var current = await scope.ServiceProvider.GetRequiredService<GroupQueries>().GetRolesAsync(group, default);
                Assert.True(current.IsSuccess, current.IsFailure ? current.Error.Code : string.Empty);
                etag = ContentVersion.Of(current.Value.Ids);
            }

            return await As(actor, new PutGroupRolesCommand(group, roles, etag));
        }
    }

    private async Task<World> WorldAsync()
    {
        var actor = new Actor();
        var stepUp = new StepUp();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddUnitsGroupsModule();
        s.AddAuthorizationModule();
        s.AddSingleton<IUserDirectory, Everyone>();
        s.AddSingleton<IActiveUserDirectory, EveryoneActive>();
        s.AddSingleton<IStepUpVerifier>(stepUp);
        s.AddSingleton<ICurrentActor>(actor);
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, UtcClock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        var world = new World { Services = s.BuildServiceProvider(), Actor = actor, StepUp = stepUp, Pg = pg };
        var owner = Guid.CreateVersion7();
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @o, 'user', @u, 'organization-owner', @u)", c);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("o", world.Org);
        cmd.Parameters.AddWithValue("u", world.Owner);
        await cmd.ExecuteNonQueryAsync();
        return world;
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    [Trait("AS", "AS-ORG-06")]
    public async Task A_member_of_a_group_or_of_a_group_inside_it_holds_its_roles_until_they_leave()
    {
        await using var w = await WorldAsync();
        var parent = await w.GroupAsync("Finance");
        var child = await w.GroupAsync("Payroll", parent.Id);
        var direct = await w.PersonAsync();
        var nested = await w.PersonAsync();
        await w.Ok(w.Owner, new AddGroupMemberCommand(parent.Id, direct));
        await w.Ok(w.Owner, new AddGroupMemberCommand(child.Id, nested));
        Assert.Empty(await w.RolesOfAsync(direct));

        var set = await w.SetRolesAsync(w.Owner, parent.Id, "auditor");

        Assert.True(set.IsSuccess, set.IsFailure ? set.Error.Code : string.Empty);
        Assert.Equal(["auditor"], await w.RolesOfAsync(direct));
        Assert.Equal(["auditor"], await w.RolesOfAsync(nested));
        Assert.Empty(await w.RolesOfAsync(direct, Guid.CreateVersion7()));
        Assert.Equal(1, await w.CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'group.roles.replace' AND outcome = 'success' AND target_id = @t", ("o", w.Org), ("t", parent.Id.ToString())));

        await w.Ok(w.Owner, new RemoveGroupMemberCommand(parent.Id, direct));
        Assert.Empty(await w.RolesOfAsync(direct));

        Assert.True((await w.SetRolesAsync(w.Owner, parent.Id)).IsSuccess);
        Assert.Empty(await w.RolesOfAsync(nested));
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    [Trait("AS", "AS-ORG-06")]
    public async Task The_next_decision_of_the_authorizer_sees_the_role_of_the_group()
    {
        await using var w = await WorldAsync();
        var group = await w.GroupAsync("Helpers");
        var person = await w.PersonAsync();
        await w.Ok(w.Owner, new AddGroupMemberCommand(group.Id, person));
        Assert.Equal("authz.denied", (await w.As(person, new CreateGroupCommand(null, null, "Mine"))).Error.Code);

        Assert.True((await w.SetRolesAsync(w.Owner, group.Id, "organization-admin")).IsSuccess);

        Assert.True((await w.As(person, new CreateGroupCommand(null, null, "Mine"))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task Ownership_platform_roles_and_roles_that_do_not_exist_are_not_given_to_a_group()
    {
        await using var w = await WorldAsync();
        var group = await w.GroupAsync("All");

        Assert.Equal("role.not_assignable", (await w.SetRolesAsync(w.Owner, group.Id, "organization-owner")).Error.Code);
        Assert.Equal("role.not_assignable", (await w.SetRolesAsync(w.Owner, group.Id, "platform-owner")).Error.Code);
        Assert.Equal("role.not_found", (await w.SetRolesAsync(w.Owner, group.Id, Guid.CreateVersion7().ToString())).Error.Code);
        Assert.Equal("role.not_found", (await w.SetRolesAsync(w.Owner, group.Id, "no-such-role")).Error.Code);
        Assert.Equal(0, await w.CountAsync("SELECT count(*) FROM units.group_role_links WHERE organization_id = @o", ("o", w.Org)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task Giving_a_group_a_role_needs_step_up_and_the_version_read()
    {
        await using var w = await WorldAsync();
        var group = await w.GroupAsync("Auditors");
        w.StepUp.Satisfied = false;
        Assert.Equal("auth.step_up_required", (await w.SetRolesFromAsync(w.Owner, group.Id, ContentVersion.Of([]), "auditor")).Error.Code);
        w.StepUp.Satisfied = true;

        Assert.Equal("group.if_match_required", (await w.As(w.Owner, new PutGroupRolesCommand(group.Id, ["auditor"], null))).Error.Code);
        Assert.True((await w.SetRolesFromAsync(w.Owner, group.Id, ContentVersion.Of([]), "auditor")).IsSuccess);
        Assert.Equal("group.roles_stale", (await w.SetRolesFromAsync(w.Owner, group.Id, ContentVersion.Of([]), "security-admin")).Error.Code);
        Assert.Equal(1, await w.CountAsync("SELECT count(*) FROM units.group_role_links WHERE organization_id = @o AND role_ref = 'auditor'", ("o", w.Org)));
    }

    // AB-14: the grant ceiling holds whichever way the role would reach a person.
    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task Nobody_hands_out_through_a_group_what_they_do_not_hold()
    {
        await using var w = await WorldAsync();
        var admin = await w.PersonAsync("organization-admin");
        var powerful = await w.GroupAsync("Security");
        var plain = await w.GroupAsync("Plain");
        var person = await w.PersonAsync();

        Assert.Equal("authz.grant_ceiling", (await w.SetRolesAsync(admin, plain.Id, "security-admin")).Error.Code);
        Assert.True((await w.SetRolesAsync(w.Owner, powerful.Id, "security-admin")).IsSuccess);

        Assert.Equal("authz.grant_ceiling", (await w.As(admin, new AddGroupMemberCommand(powerful.Id, person))).Error.Code);
        Assert.Equal("authz.grant_ceiling", (await w.As(admin, PatchGroupCommand.MoveTo(plain.Id, powerful.Id))).Error.Code);
        Assert.Empty(await w.RolesOfAsync(person));
        Assert.Equal(0, await w.CountAsync("SELECT count(*) FROM units.group_members WHERE organization_id = @o", ("o", w.Org)));
        Assert.Equal(0, await w.CountAsync("SELECT count(*) FROM units.groups WHERE organization_id = @o AND parent_id IS NOT NULL", ("o", w.Org)));
    }

    // AB-14: unit-admin may manage group members, but not who holds which role.
    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task Without_role_assign_the_members_of_a_group_with_roles_cannot_be_changed()
    {
        await using var w = await WorldAsync();
        var unitAdmin = await w.PersonAsync("unit-admin");
        var auditors = await w.GroupAsync("Auditors");
        var inside = await w.GroupAsync("Interns", auditors.Id);
        var plain = await w.GroupAsync("Plain");
        var person = await w.PersonAsync();
        await w.Ok(w.Owner, new AddGroupMemberCommand(auditors.Id, person));
        Assert.True((await w.SetRolesAsync(w.Owner, auditors.Id, "auditor")).IsSuccess);

        Assert.Equal("authz.denied", (await w.As(unitAdmin, new AddGroupMemberCommand(auditors.Id, unitAdmin))).Error.Code);
        Assert.Equal("authz.denied", (await w.As(unitAdmin, new AddGroupMemberCommand(inside.Id, unitAdmin))).Error.Code);
        Assert.Equal("authz.denied", (await w.As(unitAdmin, new RemoveGroupMemberCommand(auditors.Id, person))).Error.Code);
        Assert.True((await w.As(unitAdmin, new AddGroupMemberCommand(plain.Id, person))).IsSuccess);
        Assert.True((await w.As(unitAdmin, new RemoveGroupMemberCommand(plain.Id, person))).IsSuccess);
        Assert.Equal(["auditor"], await w.RolesOfAsync(person));
        Assert.DoesNotContain("auditor", await w.RolesOfAsync(unitAdmin));
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task Taking_roles_away_by_moving_or_deleting_a_group_needs_step_up()
    {
        await using var w = await WorldAsync();
        var auditors = await w.GroupAsync("Auditors");
        var inside = await w.GroupAsync("Interns", auditors.Id);
        Assert.True((await w.SetRolesAsync(w.Owner, auditors.Id, "auditor")).IsSuccess);
        w.StepUp.Satisfied = false;

        Assert.Equal("auth.step_up_required", (await w.As(w.Owner, PatchGroupCommand.MoveTo(inside.Id, null))).Error.Code);
        Assert.Equal("auth.step_up_required", (await w.As(w.Owner, new DeleteGroupCommand(inside.Id))).Error.Code);
        Assert.True((await w.As(w.Owner, PatchGroupCommand.RenameTo(inside.Id, "Trainees"))).IsSuccess);

        w.StepUp.Satisfied = true;
        Assert.True((await w.As(w.Owner, PatchGroupCommand.MoveTo(inside.Id, null))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task A_role_a_group_holds_is_not_deleted_and_the_links_go_with_the_group()
    {
        await using var w = await WorldAsync();
        var role = await w.Ok(w.Owner, new CreateCustomRoleCommand("Support", null, ["user.read"], null));
        var group = await w.GroupAsync("Support");
        Assert.True((await w.SetRolesAsync(w.Owner, group.Id, role.Id)).IsSuccess);

        Assert.Equal("role.in_use", (await w.As(w.Owner, new DeleteCustomRoleCommand(role.Id))).Error.Code);

        await w.Ok(w.Owner, new DeleteGroupCommand(group.Id));
        Assert.Equal(0, await w.CountAsync("SELECT count(*) FROM units.group_role_links WHERE organization_id = @o", ("o", w.Org)));
        Assert.True((await w.As(w.Owner, new DeleteCustomRoleCommand(role.Id))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task A_group_of_another_organization_is_not_found()
    {
        await using var a = await WorldAsync();
        await using var b = await WorldAsync();
        var group = await a.GroupAsync("Theirs");

        Assert.Equal("group.not_found", (await b.As(b.Owner, new PutGroupRolesCommand(group.Id, ["auditor"], ContentVersion.Of([])))).Error.Code);
    }

    // FR-ORG-001, FR-ORG-003: two moves at once must not put each under the other.
    [Fact]
    [Trait("FR", "FR-ORG-003")]
    [Trait("AS", "AS-ORG-05")]
    public async Task Two_moves_at_once_never_make_a_cycle()
    {
        await using var w = await WorldAsync();
        for (var round = 0; round < 20; round++)
        {
            var a = await w.GroupAsync($"a{round}");
            var b = await w.GroupAsync($"b{round}");
            var u = await w.Ok(w.Owner, new CreateUnitCommand(null, $"u{round}"));
            var v = await w.Ok(w.Owner, new CreateUnitCommand(null, $"v{round}"));
            w.Actor.Id = w.Owner;

            async Task<bool> SendAsync<T>(ICommand<T> command)
            {
                await using var scope = w.Scope(w.Org);
                return (await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command)).IsSuccess;
            }

            var groups = await Task.WhenAll(Task.Run(() => SendAsync(PatchGroupCommand.MoveTo(a.Id, b.Id))), Task.Run(() => SendAsync(PatchGroupCommand.MoveTo(b.Id, a.Id))));
            var units = await Task.WhenAll(Task.Run(() => SendAsync(PatchUnitCommand.MoveTo(u.Id, v.Id))), Task.Run(() => SendAsync(PatchUnitCommand.MoveTo(v.Id, u.Id))));

            Assert.Equal(1, groups.Count(ok => ok));
            Assert.Equal(1, units.Count(ok => ok));
        }
    }
}
