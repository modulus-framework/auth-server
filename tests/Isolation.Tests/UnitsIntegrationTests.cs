using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UnitsGroups.Application;
using Synvro.Modules.UnitsGroups.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Module 005 on a real database: the unit tree is kept by commands, per organization, row-level security behind it (FR-ORG-001, AS-ORG-01).</summary>
[Collection("postgres")]
public sealed class UnitsIntegrationTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier, IRoleGrantGate
    {
        public Task<Result> CheckAsync(IReadOnlyCollection<string> gained, IReadOnlyCollection<string> lost, CancellationToken cancellationToken) => Task.FromResult(Result.Success());

        public Task<Result> CheckUnitAdminAsync(Guid unitId, CancellationToken cancellationToken) => Task.FromResult(Result.Success());

        public HashSet<string> Denied { get; } = [];

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(!Denied.Contains(permission));

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-units";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    /// <summary>The users of the organizations of this test: only these exist (module 004 answers in the real host).</summary>
    private sealed class Users : IUserDirectory
    {
        public HashSet<(Guid Organization, Guid User)> Known { get; } = [];

        public Task<bool> ExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(Known.Contains((organizationId, userId)));
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;
    private readonly Allow _allow = new();
    private readonly Users _users = new();

    public async Task InitializeAsync() =>
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddLogging();
                    s.AddSynvroCommands();
                    s.AddSynvroPersistence(pg.AppConnectionString);
                    s.AddUnitsGroupsModule();
                    s.AddSingleton<IUserDirectory>(_users);
                    s.AddSingleton<IPermissionAuthorizer>(_allow);
                    s.AddSingleton<IStepUpVerifier>(_allow);
                    s.AddSingleton<IRoleGrantGate>(_allow);
                    s.AddSingleton<ICurrentActor, Admin>();
                    s.AddSingleton<ICorrelationContext, Correlation>();
                    s.AddSingleton<IClock, UtcClock>();
                    s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                })
                .Configure(_ => { }))
            .StartAsync();

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private async Task<Result<T>> SendAsync<T>(Guid org, ICommand<T> command)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), "x", new Uri("https://x.auth.localhost/")));
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    private async Task<UnitDto> CreateAsync(Guid org, string name, Guid? parent = null)
    {
        var created = await SendAsync(org, new CreateUnitCommand(parent, name));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : string.Empty);
        return created.Value;
    }

    private async Task<string> ScalarAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in ps)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-01")]
    public async Task A_hierarchy_stops_at_level_five_and_a_sixth_is_refused_with_nothing_stored()
    {
        var unit = await CreateAsync(OrgA, "L1");
        for (var level = 2; level <= 5; level++)
        {
            unit = await CreateAsync(OrgA, "L" + level, unit.Id);
        }

        var sixth = await SendAsync(OrgA, new CreateUnitCommand(unit.Id, "L6"));

        Assert.Equal(5, unit.Depth);
        Assert.True(sixth.IsFailure);
        Assert.Equal("unit.too_deep", sixth.Error.Code);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM units.units WHERE organization_id = @o AND name = 'L6'", ("o", OrgA)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'unit.create' AND outcome = 'success' AND target_id = @t", ("o", OrgA), ("t", unit.Id.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task A_name_is_unique_among_the_siblings_ignoring_case_and_free_under_another_parent_or_in_another_organization()
    {
        var parent = await CreateAsync(OrgA, "Sales");
        await CreateAsync(OrgA, "EMEA", parent.Id);

        var twin = await SendAsync(OrgA, new CreateUnitCommand(parent.Id, "emea"));
        var rootTwin = await SendAsync(OrgA, new CreateUnitCommand(null, "SALES"));

        Assert.Equal("unit.name_taken", twin.Error.Code);
        Assert.Equal("unit.name_taken", rootTwin.Error.Code);
        Assert.True((await SendAsync(OrgA, new CreateUnitCommand(null, "EMEA"))).IsSuccess);        // a root, not a sibling of the first
        Assert.True((await SendAsync(OrgB, new CreateUnitCommand(null, "Sales"))).IsSuccess);        // another organization
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-01")]
    public async Task A_subtree_moves_with_its_unit_and_a_cycle_or_a_too_deep_move_changes_nothing()
    {
        var a = await CreateAsync(OrgA, "A");
        var b = await CreateAsync(OrgA, "B", a.Id);
        var c = await CreateAsync(OrgA, "C", b.Id);
        var other = await CreateAsync(OrgA, "Other");
        var deep = other;
        for (var level = 2; level <= 4; level++)
        {
            deep = await CreateAsync(OrgA, "D" + level, deep.Id);
        }

        var cycle = await SendAsync(OrgA, PatchUnitCommand.MoveTo(a.Id, c.Id));
        var tooDeep = await SendAsync(OrgA, PatchUnitCommand.MoveTo(b.Id, deep.Id)); // B and C below level 4: levels 5 and 6
        var moved = await SendAsync(OrgA, PatchUnitCommand.MoveTo(c.Id, deep.Id));   // C alone lands on level 5

        Assert.Equal("unit.cycle", cycle.Error.Code);
        Assert.Equal("unit.too_deep", tooDeep.Error.Code);
        Assert.True(moved.IsSuccess);
        Assert.Equal(5, moved.Value.Depth);
        Assert.Equal("2", await ScalarAsync("SELECT depth FROM units.units WHERE id = @i", ("i", b.Id)));

        var again = await SendAsync(OrgA, PatchUnitCommand.MoveTo(b.Id, null)); // B to a root: nothing below it any more
        Assert.Equal(1, again.Value.Depth);
        Assert.Equal("1", await ScalarAsync("SELECT depth FROM units.units WHERE id = @i", ("i", b.Id)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task Moving_a_unit_with_units_below_it_rewrites_their_depth_and_path()
    {
        var a = await CreateAsync(OrgA, "A2");
        var b = await CreateAsync(OrgA, "B2", a.Id);
        var c = await CreateAsync(OrgA, "C2", b.Id);
        var target = await CreateAsync(OrgA, "T2");

        var moved = await SendAsync(OrgA, PatchUnitCommand.MoveTo(b.Id, target.Id));

        Assert.True(moved.IsSuccess);
        Assert.Equal("3", await ScalarAsync("SELECT depth FROM units.units WHERE id = @i", ("i", c.Id)));
        Assert.Equal($"/{target.Id}/{b.Id}/{c.Id}/", await ScalarAsync("SELECT path FROM units.units WHERE id = @i", ("i", c.Id)));
        Assert.Equal($"/{a.Id}/", await ScalarAsync("SELECT path FROM units.units WHERE id = @i", ("i", a.Id)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-02")]
    public async Task Another_organization_cannot_see_rename_move_or_disable_a_unit_and_a_parent_of_another_organization_is_not_found()
    {
        var unit = await CreateAsync(OrgA, "Private");
        var foreign = await CreateAsync(OrgB, "Foreign");

        Assert.Equal("unit.not_found", (await SendAsync(OrgB, PatchUnitCommand.RenameTo(unit.Id, "Taken"))).Error.Code);
        Assert.Equal("unit.not_found", (await SendAsync(OrgB, PatchUnitCommand.MoveTo(unit.Id, null))).Error.Code);
        Assert.Equal("unit.not_found", (await SendAsync(OrgB, PatchUnitCommand.SetDisabled(unit.Id, true))).Error.Code);
        Assert.Equal("unit.not_found", (await SendAsync(OrgA, new CreateUnitCommand(foreign.Id, "Child"))).Error.Code);
        Assert.Equal("unit.not_found", (await SendAsync(OrgA, PatchUnitCommand.MoveTo(unit.Id, foreign.Id))).Error.Code);
        Assert.Equal("Private", await ScalarAsync("SELECT name FROM units.units WHERE id = @i", ("i", unit.Id)));

        // Row-level security, not only the commands: the application role sees nothing without an organization and only its own with one.
        await using var c = await pg.App.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var none = new NpgsqlCommand("SELECT count(*) FROM units.units", c, tx))
        {
            Assert.Equal(0L, (long)(await none.ExecuteScalarAsync())!);
        }

        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, true)", c, tx))
        {
            set.Parameters.AddWithValue("o", OrgB.ToString());
            await set.ExecuteScalarAsync();
        }

        await using var seen = new NpgsqlCommand("SELECT count(*) FROM units.units WHERE name = 'Private'", c, tx);
        Assert.Equal(0L, (long)(await seen.ExecuteScalarAsync())!);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task Rename_and_status_changes_are_audited_and_a_disabled_unit_takes_no_new_child_until_enabled()
    {
        var unit = await CreateAsync(OrgA, "Ops");

        var renamed = await SendAsync(OrgA, PatchUnitCommand.RenameTo(unit.Id, " Operations "));
        var disabled = await SendAsync(OrgA, PatchUnitCommand.SetDisabled(unit.Id, true));
        var refused = await SendAsync(OrgA, new CreateUnitCommand(unit.Id, "Night"));
        var enabled = await SendAsync(OrgA, PatchUnitCommand.SetDisabled(unit.Id, false));
        var allowed = await SendAsync(OrgA, new CreateUnitCommand(unit.Id, "Night"));

        Assert.Equal("Operations", renamed.Value.Name);
        Assert.Equal("Disabled", disabled.Value.Status);
        Assert.Equal("unit.disabled", refused.Error.Code);
        Assert.Equal("Active", enabled.Value.Status);
        Assert.True(allowed.IsSuccess);
        foreach (var action in new[] { "unit.rename", "unit.disable", "unit.enable" })
        {
            Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = @a AND target_id = @t", ("o", OrgA), ("a", action), ("t", unit.Id.ToString())));
        }
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task Without_the_permission_nothing_changes_and_the_refusal_is_recorded()
    {
        var unit = await CreateAsync(OrgA, "Guarded");
        _allow.Denied.Add("unit.update");
        try
        {
            var refused = await SendAsync(OrgA, PatchUnitCommand.RenameTo(unit.Id, "Hacked"));

            Assert.Equal("authz.denied", refused.Error.Code);
            Assert.Equal("Guarded", await ScalarAsync("SELECT name FROM units.units WHERE id = @i", ("i", unit.Id)));
        }
        finally
        {
            _allow.Denied.Clear();
        }
    }

    private Guid NewUser(Guid org)
    {
        var id = Guid.CreateVersion7();
        _users.Known.Add((org, id));
        return id;
    }

    [Fact]
    [Trait("FR", "FR-ORG-002")]
    [Trait("AS", "AS-ORG-04")]
    public async Task A_person_is_a_member_of_several_units_with_a_role_in_each_and_changing_the_role_keeps_one_membership()
    {
        var sales = await CreateAsync(OrgA, "MS " + Guid.NewGuid().ToString("N")[..6]);
        var ops = await CreateAsync(OrgA, "MO " + Guid.NewGuid().ToString("N")[..6]);
        var user = NewUser(OrgA);

        var first = await SendAsync(OrgA, new AddUnitMemberCommand(sales.Id, user, "member"));
        var second = await SendAsync(OrgA, new AddUnitMemberCommand(ops.Id, user, "unit-admin"));
        var again = await SendAsync(OrgA, new AddUnitMemberCommand(sales.Id, user, "unit-admin"));

        Assert.True(first.Value.Created);
        Assert.True(second.Value.Created);
        Assert.False(again.Value.Created);          // already a member: the role is set, nothing is added
        Assert.Equal("unit-admin", again.Value.Role);
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM units.unit_members WHERE user_id = @u", ("u", user)));
        Assert.Equal("unit-admin", await ScalarAsync("SELECT role FROM units.unit_members WHERE unit_id = @i AND user_id = @u", ("i", sales.Id), ("u", user)));
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'unit.member.add' AND target_id = @t", ("o", OrgA), ("t", sales.Id.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-ORG-002")]
    public async Task Only_a_user_of_the_organization_a_known_role_and_an_enabled_unit_are_accepted()
    {
        var unit = await CreateAsync(OrgA, "MU " + Guid.NewGuid().ToString("N")[..6]);
        var user = NewUser(OrgA);
        var foreign = NewUser(OrgB);

        Assert.Equal("user.not_found", (await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, Guid.CreateVersion7(), "member"))).Error.Code);
        Assert.Equal("user.not_found", (await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, foreign, "member"))).Error.Code); // a user of another organization
        Assert.Equal("unit.member_role_invalid", (await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, user, "owner"))).Error.Code);
        Assert.Equal("unit.member_role_invalid", (await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, user, null))).Error.Code);
        Assert.Equal("unit.not_found", (await SendAsync(OrgB, new AddUnitMemberCommand(unit.Id, foreign, "member"))).Error.Code);   // a unit of another organization
        await SendAsync(OrgA, PatchUnitCommand.SetDisabled(unit.Id, true));
        Assert.Equal("unit.disabled", (await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, user, "member"))).Error.Code);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM units.unit_members WHERE unit_id = @i", ("i", unit.Id)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-002")]
    public async Task A_member_is_removed_once_and_removing_again_succeeds_and_another_organization_cannot_remove()
    {
        var unit = await CreateAsync(OrgA, "MR " + Guid.NewGuid().ToString("N")[..6]);
        var user = NewUser(OrgA);
        await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, user, "member"));

        Assert.Equal("unit.not_found", (await SendAsync(OrgB, new RemoveUnitMemberCommand(unit.Id, user))).Error.Code);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM units.unit_members WHERE unit_id = @i", ("i", unit.Id)));

        Assert.True((await SendAsync(OrgA, new RemoveUnitMemberCommand(unit.Id, user))).IsSuccess);
        Assert.True((await SendAsync(OrgA, new RemoveUnitMemberCommand(unit.Id, user))).IsSuccess); // a repeat after a failure finishes the job
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM units.unit_members WHERE unit_id = @i", ("i", unit.Id)));
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'unit.member.remove' AND target_id = @t", ("o", OrgA), ("t", unit.Id.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-ORG-002")]
    public async Task Membership_rows_are_isolated_by_row_level_security_too()
    {
        var unit = await CreateAsync(OrgA, "MI " + Guid.NewGuid().ToString("N")[..6]);
        await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, NewUser(OrgA), "member"));

        await using var c = await pg.App.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, true)", c, tx))
        {
            set.Parameters.AddWithValue("o", OrgB.ToString());
            await set.ExecuteScalarAsync();
        }

        await using var seen = new NpgsqlCommand("SELECT count(*) FROM units.unit_members WHERE unit_id = @i", c, tx);
        seen.Parameters.AddWithValue("i", unit.Id);
        Assert.Equal(0L, (long)(await seen.ExecuteScalarAsync())!);
    }

    private async Task<bool> UnitExistsAsync(Guid id) => await ScalarAsync("SELECT count(*) FROM units.units WHERE id = @i", ("i", id)) == "1";

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-08")]
    public async Task A_unit_without_members_or_units_below_is_deleted_and_audited_and_a_repeat_is_not_found()
    {
        var unit = await CreateAsync(OrgA, "DX " + Guid.NewGuid().ToString("N")[..6]);

        var deleted = await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, null, null));
        var again = await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, null, null));

        Assert.True(deleted.IsSuccess);
        Assert.False(await UnitExistsAsync(unit.Id));
        Assert.Equal("unit.not_found", again.Error.Code);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'unit.delete' AND outcome = 'success' AND target_id = @t", ("o", OrgA), ("t", unit.Id.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-08")]
    public async Task With_the_block_strategy_a_unit_with_members_is_refused_and_nothing_changes()
    {
        var unit = await CreateAsync(OrgA, "DB " + Guid.NewGuid().ToString("N")[..6]);
        await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, NewUser(OrgA), "member"));

        var byDefault = await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, null, null));
        var explicitBlock = await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, "block", null));

        Assert.Equal("unit.has_members", byDefault.Error.Code);
        Assert.Equal("unit.has_members", explicitBlock.Error.Code);
        Assert.True(await UnitExistsAsync(unit.Id));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM units.unit_members WHERE unit_id = @i", ("i", unit.Id)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-08")]
    public async Task With_the_reassign_strategy_members_move_to_the_chosen_unit_and_the_higher_role_wins_where_they_were_there_already()
    {
        var from = await CreateAsync(OrgA, "DF " + Guid.NewGuid().ToString("N")[..6]);
        var to = await CreateAsync(OrgA, "DT " + Guid.NewGuid().ToString("N")[..6]);
        var plain = NewUser(OrgA);
        var both = NewUser(OrgA);
        var higherThere = NewUser(OrgA);
        await SendAsync(OrgA, new AddUnitMemberCommand(from.Id, plain, "member"));
        await SendAsync(OrgA, new AddUnitMemberCommand(from.Id, both, "unit-admin"));
        await SendAsync(OrgA, new AddUnitMemberCommand(to.Id, both, "member"));
        await SendAsync(OrgA, new AddUnitMemberCommand(from.Id, higherThere, "member"));
        await SendAsync(OrgA, new AddUnitMemberCommand(to.Id, higherThere, "unit-admin"));

        var deleted = await SendAsync(OrgA, new DeleteUnitCommand(from.Id, "reassign", to.Id));

        Assert.True(deleted.IsSuccess, deleted.IsFailure ? deleted.Error.Code : string.Empty);
        Assert.False(await UnitExistsAsync(from.Id));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM units.unit_members WHERE unit_id = @i", ("i", from.Id)));
        Assert.Equal("member", await ScalarAsync("SELECT role FROM units.unit_members WHERE unit_id = @i AND user_id = @u", ("i", to.Id), ("u", plain)));
        Assert.Equal("unit-admin", await ScalarAsync("SELECT role FROM units.unit_members WHERE unit_id = @i AND user_id = @u", ("i", to.Id), ("u", both)));
        Assert.Equal("unit-admin", await ScalarAsync("SELECT role FROM units.unit_members WHERE unit_id = @i AND user_id = @u", ("i", to.Id), ("u", higherThere)));
        Assert.Equal("3", await ScalarAsync("SELECT count(*) FROM units.unit_members WHERE unit_id = @i", ("i", to.Id)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-08")]
    public async Task A_bad_strategy_or_target_changes_nothing()
    {
        var unit = await CreateAsync(OrgA, "DR " + Guid.NewGuid().ToString("N")[..6]);
        var other = await CreateAsync(OrgA, "DO " + Guid.NewGuid().ToString("N")[..6]);
        var foreign = await CreateAsync(OrgB, "DZ " + Guid.NewGuid().ToString("N")[..6]);
        await SendAsync(OrgA, new AddUnitMemberCommand(unit.Id, NewUser(OrgA), "member"));

        Assert.Equal("unit.delete_strategy_invalid", (await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, "cascade", null))).Error.Code);
        Assert.Equal("unit.delete_strategy_invalid", (await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, "reassign", null))).Error.Code);       // a target is required
        Assert.Equal("unit.delete_strategy_invalid", (await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, "reassign", unit.Id))).Error.Code);   // not itself
        Assert.Equal("unit.not_found", (await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, "reassign", Guid.CreateVersion7()))).Error.Code);
        Assert.Equal("unit.not_found", (await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, "reassign", foreign.Id))).Error.Code);               // a unit of another organization
        await SendAsync(OrgA, PatchUnitCommand.SetDisabled(other.Id, true));
        Assert.Equal("unit.disabled", (await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, "reassign", other.Id))).Error.Code);
        Assert.Equal("unit.not_found", (await SendAsync(OrgB, new DeleteUnitCommand(unit.Id, null, null))).Error.Code);

        Assert.True(await UnitExistsAsync(unit.Id));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM units.unit_members WHERE unit_id = @i", ("i", unit.Id)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-08")]
    public async Task A_unit_with_units_below_it_is_not_deleted_until_they_are_moved_or_deleted()
    {
        var parent = await CreateAsync(OrgA, "DP " + Guid.NewGuid().ToString("N")[..6]);
        var child = await CreateAsync(OrgA, "DC", parent.Id);

        Assert.Equal("unit.has_children", (await SendAsync(OrgA, new DeleteUnitCommand(parent.Id, null, null))).Error.Code);
        Assert.True(await UnitExistsAsync(parent.Id));

        Assert.True((await SendAsync(OrgA, PatchUnitCommand.MoveTo(child.Id, null))).IsSuccess);
        Assert.True((await SendAsync(OrgA, new DeleteUnitCommand(parent.Id, null, null))).IsSuccess);
        Assert.False(await UnitExistsAsync(parent.Id));
        Assert.True(await UnitExistsAsync(child.Id));
    }

    private async Task<GroupDto> GroupAsync(Guid org, string name, Guid? unit = null, Guid? parent = null)
    {
        var created = await SendAsync(org, new CreateGroupCommand(unit, parent, name));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : string.Empty);
        return created.Value;
    }

    private static string Tag() => Guid.NewGuid().ToString("N")[..6];

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public async Task A_group_is_organization_wide_or_in_a_unit_and_a_child_takes_the_scope_of_its_parent()
    {
        var unit = await CreateAsync(OrgA, "GU " + Tag());
        var wide = await GroupAsync(OrgA, "Wide " + Tag());
        var scoped = await GroupAsync(OrgA, "Scoped " + Tag(), unit.Id);
        var child = await GroupAsync(OrgA, "Child", parent: scoped.Id);

        Assert.Null(wide.UnitId);
        Assert.Equal(unit.Id, scoped.UnitId);
        Assert.Equal(unit.Id, child.UnitId);
        Assert.Equal(2, child.Depth);
        Assert.Equal("group.scope_mismatch", (await SendAsync(OrgA, new CreateGroupCommand(Guid.CreateVersion7(), scoped.Id, "X"))).Error.Code);
        Assert.Equal("unit.not_found", (await SendAsync(OrgA, new CreateGroupCommand(Guid.CreateVersion7(), null, "Y"))).Error.Code);     // a unit that does not exist
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'group.create' AND target_id = @t", ("o", OrgA), ("t", child.Id.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    [Trait("AS", "AS-ORG-05")]
    public async Task Groups_nest_to_five_levels_a_cycle_is_refused_and_a_move_takes_the_groups_below_along()
    {
        var a = await GroupAsync(OrgA, "NA " + Tag());
        var b = await GroupAsync(OrgA, "NB", parent: a.Id);
        var c = await GroupAsync(OrgA, "NC", parent: b.Id);
        var d = await GroupAsync(OrgA, "ND", parent: c.Id);
        var e = await GroupAsync(OrgA, "NE", parent: d.Id);

        Assert.Equal("group.too_deep", (await SendAsync(OrgA, new CreateGroupCommand(null, e.Id, "NF"))).Error.Code);
        Assert.Equal("group.cycle", (await SendAsync(OrgA, PatchGroupCommand.MoveTo(a.Id, c.Id))).Error.Code);
        Assert.Equal("1", await ScalarAsync("SELECT depth FROM units.groups WHERE id = @i", ("i", a.Id)));

        var other = await GroupAsync(OrgA, "NO " + Tag());
        var moved = await SendAsync(OrgA, PatchGroupCommand.MoveTo(c.Id, other.Id));
        Assert.True(moved.IsSuccess);
        Assert.Equal("4", await ScalarAsync("SELECT depth FROM units.groups WHERE id = @i", ("i", e.Id)));
        Assert.Equal($"/{other.Id}/{c.Id}/{d.Id}/{e.Id}/", await ScalarAsync("SELECT path FROM units.groups WHERE id = @i", ("i", e.Id)));
        Assert.Equal("group.too_deep", (await SendAsync(OrgA, PatchGroupCommand.MoveTo(a.Id, e.Id))).Error.Code); // E is at level 4: A and B below it would be levels 5 and 6
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public async Task A_group_name_is_unique_among_its_siblings_in_the_same_scope_ignoring_case()
    {
        var unit = await CreateAsync(OrgA, "GN " + Tag());
        var name = "Dev " + Tag();
        await GroupAsync(OrgA, name);

        Assert.Equal("group.name_taken", (await SendAsync(OrgA, new CreateGroupCommand(null, null, name.ToUpperInvariant()))).Error.Code);
        Assert.True((await SendAsync(OrgA, new CreateGroupCommand(unit.Id, null, name))).IsSuccess);   // the same name in a unit
        Assert.True((await SendAsync(OrgB, new CreateGroupCommand(null, null, name))).IsSuccess);      // and in another organization
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public async Task Group_members_are_added_once_removed_again_and_only_people_of_the_organization_count()
    {
        var group = await GroupAsync(OrgA, "GM " + Tag());
        var user = NewUser(OrgA);

        var first = await SendAsync(OrgA, new AddGroupMemberCommand(group.Id, user));
        var second = await SendAsync(OrgA, new AddGroupMemberCommand(group.Id, user));

        Assert.True(first.Value.Created);
        Assert.False(second.Value.Created);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM units.group_members WHERE group_id = @i", ("i", group.Id)));
        Assert.Equal("user.not_found", (await SendAsync(OrgA, new AddGroupMemberCommand(group.Id, NewUser(OrgB)))).Error.Code);
        Assert.Equal("group.not_found", (await SendAsync(OrgB, new AddGroupMemberCommand(group.Id, NewUser(OrgB)))).Error.Code);
        Assert.True((await SendAsync(OrgA, new RemoveGroupMemberCommand(group.Id, user))).IsSuccess);
        Assert.True((await SendAsync(OrgA, new RemoveGroupMemberCommand(group.Id, user))).IsSuccess);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM units.group_members WHERE group_id = @i", ("i", group.Id)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public async Task Deleting_a_group_takes_its_members_with_it_but_not_while_groups_are_inside_it()
    {
        var parent = await GroupAsync(OrgA, "GD " + Tag());
        var child = await GroupAsync(OrgA, "GDC", parent: parent.Id);
        await SendAsync(OrgA, new AddGroupMemberCommand(child.Id, NewUser(OrgA)));

        Assert.Equal("group.has_children", (await SendAsync(OrgA, new DeleteGroupCommand(parent.Id))).Error.Code);
        Assert.Equal("group.not_found", (await SendAsync(OrgB, new DeleteGroupCommand(child.Id))).Error.Code);
        Assert.True((await SendAsync(OrgA, new DeleteGroupCommand(child.Id))).IsSuccess);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM units.group_members WHERE group_id = @i", ("i", child.Id)));
        Assert.True((await SendAsync(OrgA, new DeleteGroupCommand(parent.Id))).IsSuccess);
        Assert.Equal("group.not_found", (await SendAsync(OrgA, new DeleteGroupCommand(parent.Id))).Error.Code);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'group.delete' AND target_id = @t", ("o", OrgA), ("t", parent.Id.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public async Task Group_rows_are_isolated_by_row_level_security_too()
    {
        var group = await GroupAsync(OrgA, "GI " + Tag());
        await SendAsync(OrgA, new AddGroupMemberCommand(group.Id, NewUser(OrgA)));
        await using var c = await pg.App.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, true)", c, tx))
        {
            set.Parameters.AddWithValue("o", OrgB.ToString());
            await set.ExecuteScalarAsync();
        }

        await using var seen = new NpgsqlCommand("SELECT (SELECT count(*) FROM units.groups WHERE id = @i) + (SELECT count(*) FROM units.group_members WHERE group_id = @i)", c, tx);
        seen.Parameters.AddWithValue("i", group.Id);
        Assert.Equal(0L, (long)(await seen.ExecuteScalarAsync())!);
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public async Task Group_commands_need_their_permissions()
    {
        var group = await GroupAsync(OrgA, "GP " + Tag());
        foreach (var permission in new[] { "group.create", "group.update", "group.delete", "group.member.manage" })
        {
            _allow.Denied.Add(permission);
        }

        try
        {
            Assert.Equal("authz.denied", (await SendAsync(OrgA, new CreateGroupCommand(null, null, "No"))).Error.Code);
            Assert.Equal("authz.denied", (await SendAsync(OrgA, PatchGroupCommand.RenameTo(group.Id, "No"))).Error.Code);
            Assert.Equal("authz.denied", (await SendAsync(OrgA, new DeleteGroupCommand(group.Id))).Error.Code);
            Assert.Equal("authz.denied", (await SendAsync(OrgA, new AddGroupMemberCommand(group.Id, NewUser(OrgA)))).Error.Code);
        }
        finally
        {
            _allow.Denied.Clear();
        }

        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM units.groups WHERE id = @i", ("i", group.Id)));
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    [Trait("AS", "AS-ORG-08")]
    public async Task A_unit_with_groups_in_it_is_not_deleted_until_they_are()
    {
        var unit = await CreateAsync(OrgA, "UG " + Tag());
        var group = await GroupAsync(OrgA, "In unit", unit.Id);

        Assert.Equal("unit.has_groups", (await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, null, null))).Error.Code);
        Assert.True(await UnitExistsAsync(unit.Id));
        Assert.True((await SendAsync(OrgA, new DeleteGroupCommand(group.Id))).IsSuccess);
        Assert.True((await SendAsync(OrgA, new DeleteUnitCommand(unit.Id, null, null))).IsSuccess);
    }
}
