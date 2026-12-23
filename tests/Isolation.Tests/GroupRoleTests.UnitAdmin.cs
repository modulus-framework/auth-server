using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.UnitsGroups.Application;

namespace Synvro.Isolation.Tests;

/// <summary>
/// What a <c>unit-admin</c> membership gives, on a real database with the real authorizer (FR-ORG-001, AS-ORG-02, AB-14): that unit and nothing else, not the units below it, and the
/// built-in role gives nothing for the organization as a whole.
/// </summary>
public sealed partial class GroupRoleTests
{
    private sealed record Units(World W, UnitDto Mine, UnitDto Other, UnitDto Below, Guid Admin) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => W.DisposeAsync();

        public async Task<Result<T>> Read<T>(Guid actor, Func<IServiceProvider, Task<Result<T>>> query)
        {
            W.Actor.Id = actor;
            await using var scope = W.Scope(W.Org);
            return await query(scope.ServiceProvider);
        }
    }

    private async Task<Units> UnitsAsync()
    {
        var w = await WorldAsync();
        var mine = await w.Ok(w.Owner, new CreateUnitCommand(null, "Mine"));
        var other = await w.Ok(w.Owner, new CreateUnitCommand(null, "Other"));
        var below = await w.Ok(w.Owner, new CreateUnitCommand(mine.Id, "Below"));
        var admin = await w.PersonAsync();
        await w.Ok(w.Owner, new AddUnitMemberCommand(mine.Id, admin, "unit-admin"));
        return new Units(w, mine, other, below, admin);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-02")]
    public async Task A_unit_administrator_manages_the_members_of_their_unit_and_of_no_other()
    {
        await using var u = await UnitsAsync();
        var w = u.W;
        var person = await w.PersonAsync();

        Assert.True((await w.As(u.Admin, new AddUnitMemberCommand(u.Mine.Id, person, "member"))).IsSuccess);
        Assert.True((await w.As(u.Admin, new RemoveUnitMemberCommand(u.Mine.Id, person))).IsSuccess);
        foreach (var unit in new[] { u.Other.Id, u.Below.Id, Guid.CreateVersion7() })
        {
            Assert.Equal("authz.denied", (await w.As(u.Admin, new AddUnitMemberCommand(unit, person, "member"))).Error.Code);
            Assert.Equal("authz.denied", (await w.As(u.Admin, new RemoveUnitMemberCommand(unit, u.Admin))).Error.Code);
            Assert.Equal("unit.not_found", (await u.Read(u.Admin, s => s.GetRequiredService<UnitQueries>().ListMembersAsync(unit, null, null, default))).Error.Code);
            Assert.Equal("unit.not_found", (await u.Read(u.Admin, s => s.GetRequiredService<UnitQueries>().GetAsync(unit, default))).Error.Code);
        }

        Assert.True((await u.Read(u.Admin, s => s.GetRequiredService<UnitQueries>().ListMembersAsync(u.Mine.Id, null, null, default))).IsSuccess);
        var listed = await u.Read(u.Admin, s => s.GetRequiredService<UnitQueries>().ListAsync(null, null, default));
        Assert.Equal([u.Mine.Id], listed.Value.Items.Select(i => i.Id));
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task A_unit_administrator_renames_their_unit_and_does_not_move_disable_create_or_delete_units()
    {
        await using var u = await UnitsAsync();
        var w = u.W;

        Assert.True((await w.As(u.Admin, PatchUnitCommand.RenameTo(u.Mine.Id, "Renamed"))).IsSuccess);
        Assert.Equal("authz.denied", (await w.As(u.Admin, PatchUnitCommand.RenameTo(u.Other.Id, "Taken over"))).Error.Code);
        Assert.Equal("authz.denied", (await w.As(u.Admin, PatchUnitCommand.MoveTo(u.Mine.Id, u.Other.Id))).Error.Code);
        Assert.Equal("authz.denied", (await w.As(u.Admin, PatchUnitCommand.SetDisabled(u.Mine.Id, true))).Error.Code);
        Assert.Equal("authz.denied", (await w.As(u.Admin, new CreateUnitCommand(u.Mine.Id, "New"))).Error.Code);
        Assert.Equal("authz.denied", (await w.As(u.Admin, new DeleteUnitCommand(u.Mine.Id, null, null))).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task A_disabled_unit_or_a_lost_membership_gives_nothing()
    {
        await using var u = await UnitsAsync();
        var w = u.W;
        var person = await w.PersonAsync();
        await w.Ok(w.Owner, PatchUnitCommand.SetDisabled(u.Mine.Id, true));
        Assert.Equal("authz.denied", (await w.As(u.Admin, new RemoveUnitMemberCommand(u.Mine.Id, person))).Error.Code);

        await w.Ok(w.Owner, PatchUnitCommand.SetDisabled(u.Mine.Id, false));
        Assert.True((await w.As(u.Admin, new RemoveUnitMemberCommand(u.Mine.Id, person))).IsSuccess);

        await w.Ok(w.Owner, new AddUnitMemberCommand(u.Mine.Id, u.Admin, "member"));
        Assert.Equal("authz.denied", (await w.As(u.Admin, new RemoveUnitMemberCommand(u.Mine.Id, person))).Error.Code);
    }

    // AB-14: the administration of a unit is given with step-up, by someone who holds what it gives.
    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task Making_a_unit_administrator_needs_step_up_and_what_it_gives()
    {
        await using var u = await UnitsAsync();
        var w = u.W;
        var person = await w.PersonAsync();
        var role = await w.Ok(w.Owner, new CreateCustomRoleCommand("Membership clerk", null, ["unit.member.manage"], null));
        var clerk = await w.PersonAsync(role.Id);

        Assert.Equal("authz.grant_ceiling", (await w.As(clerk, new AddUnitMemberCommand(u.Other.Id, person, "unit-admin"))).Error.Code);
        Assert.True((await w.As(clerk, new AddUnitMemberCommand(u.Other.Id, person, "member"))).IsSuccess);
        w.StepUp.Satisfied = false;
        Assert.Equal("auth.step_up_required", (await w.As(w.Owner, new AddUnitMemberCommand(u.Other.Id, person, "unit-admin"))).Error.Code);
        await w.Ok(w.Owner, new DeleteUnitCommand(u.Below.Id, null, null));
        Assert.Equal("auth.step_up_required", (await w.As(w.Owner, new DeleteUnitCommand(u.Mine.Id, "reassign", u.Other.Id))).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task The_unit_administrator_role_is_not_assigned_for_the_organization_and_gives_nothing_if_it_is()
    {
        await using var w = await WorldAsync();
        var person = await w.PersonAsync();
        var group = await w.GroupAsync("All");
        var unit = await w.Ok(w.Owner, new CreateUnitCommand(null, "Sales"));

        Assert.Equal("role.not_assignable", (await w.As(w.Owner, new AssignRoleCommand(person, "unit-admin", null))).Error.Code);
        Assert.Equal("role.not_assignable", (await w.SetRolesAsync(w.Owner, group.Id, "unit-admin")).Error.Code);

        var holder = await w.PersonAsync("unit-admin"); // an assignment written before the rule
        Assert.Empty(await w.RolesOfAsync(holder));
        Assert.Equal("authz.denied", (await w.As(holder, new RemoveUnitMemberCommand(unit.Id, person))).Error.Code);
    }

    // AB-14: in the groups of their unit, a unit administrator manages members of the unit only, and no group that carries roles.
    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task A_unit_administrator_manages_the_groups_of_their_unit_only_and_without_handing_out_roles()
    {
        await using var u = await UnitsAsync();
        var w = u.W;
        var own = await w.Ok(w.Owner, new CreateGroupCommand(u.Mine.Id, null, "Team"));
        var carrying = await w.Ok(w.Owner, new CreateGroupCommand(u.Mine.Id, null, "Auditors"));
        var foreign = await w.Ok(w.Owner, new CreateGroupCommand(u.Other.Id, null, "Theirs"));
        var wide = await w.GroupAsync("Everyone");
        Assert.True((await w.SetRolesAsync(w.Owner, carrying.Id, "auditor")).IsSuccess);
        var member = await w.PersonAsync();
        var outsider = await w.PersonAsync();
        await w.Ok(w.Owner, new AddUnitMemberCommand(u.Mine.Id, member, "member"));

        Assert.True((await w.As(u.Admin, new AddGroupMemberCommand(own.Id, member))).IsSuccess);
        Assert.True((await w.As(u.Admin, new RemoveGroupMemberCommand(own.Id, member))).IsSuccess);
        Assert.Equal("authz.denied", (await w.As(u.Admin, new AddGroupMemberCommand(own.Id, outsider))).Error.Code);
        Assert.Equal("authz.denied", (await w.As(u.Admin, new AddGroupMemberCommand(carrying.Id, member))).Error.Code);
        foreach (var group in new[] { foreign.Id, wide.Id })
        {
            Assert.Equal("authz.denied", (await w.As(u.Admin, new AddGroupMemberCommand(group, member))).Error.Code);
            Assert.Equal("group.not_found", (await u.Read(u.Admin, s => s.GetRequiredService<GroupQueries>().ListMembersAsync(group, null, null, default))).Error.Code);
        }

        var listed = await u.Read(u.Admin, s => s.GetRequiredService<GroupQueries>().ListAsync(null, null, default));
        Assert.Equal(new[] { own.Id, carrying.Id }.Order(), listed.Value.Items.Select(i => i.Id).Order());
    }
}
