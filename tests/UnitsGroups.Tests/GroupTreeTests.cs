using Synvro.Modules.UnitsGroups.Domain;

namespace Synvro.Modules.UnitsGroups.Tests;

/// <summary>FR-ORG-003, AS-ORG-05: groups nest at most 5 levels deep without a cycle, and a child belongs to the scope of its parent.</summary>
public class GroupTreeTests
{
    private static Group Root(Guid? unit = null, string name = "Staff") => Group.CreateRoot(Guid.CreateVersion7(), unit, name).Value;

    private static Group Chain(int levels)
    {
        var group = Root(null, "G1");
        for (var level = 2; level <= levels; level++)
        {
            group = Group.CreateChild(Guid.CreateVersion7(), group, null, "G" + level).Value;
        }

        return group;
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    [Trait("AS", "AS-ORG-05")]
    public void A_group_is_organization_wide_or_in_a_unit_and_a_child_is_one_deeper_with_its_parents_path()
    {
        var unit = Guid.CreateVersion7();
        var wide = Root();
        var scoped = Root(unit, "Team");
        var child = Group.CreateChild(Guid.CreateVersion7(), scoped, null, "Leads").Value;

        Assert.Null(wide.UnitId);
        Assert.Equal(unit, scoped.UnitId);
        Assert.Equal(unit, child.UnitId);                  // inherited: the scope of the parent
        Assert.Equal(2, child.Depth);
        Assert.Equal($"/{scoped.Id}/{child.Id}/", child.Path);
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public void A_child_may_name_its_parents_unit_but_not_another_scope()
    {
        var unit = Guid.CreateVersion7();
        var parent = Root(unit, "P");

        Assert.True(Group.CreateChild(Guid.CreateVersion7(), parent, unit, "Same").IsSuccess);
        var other = Group.CreateChild(Guid.CreateVersion7(), parent, Guid.CreateVersion7(), "Other");
        var wide = Group.CreateChild(Guid.CreateVersion7(), parent, Guid.Empty, "Wide");

        Assert.Equal("group.scope_mismatch", other.Error.Code);
        Assert.Equal("group.scope_mismatch", wide.Error.Code);
        Assert.True(Group.CreateChild(Guid.CreateVersion7(), Root(), Guid.Empty, "Wide under wide").IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    [Trait("AS", "AS-ORG-05")]
    public void A_sixth_level_is_refused()
    {
        var sixth = Group.CreateChild(Guid.CreateVersion7(), Chain(5), null, "G6");

        Assert.Equal(5, Chain(5).Depth);
        Assert.Equal("group.too_deep", sixth.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    [Trait("AS", "AS-ORG-05")]
    public void A_group_cannot_be_moved_under_itself_or_a_group_inside_it_so_a_contains_b_contains_a_is_refused()
    {
        var a = Root();
        var b = Group.CreateChild(Guid.CreateVersion7(), a, null, "B").Value;
        var c = Group.CreateChild(Guid.CreateVersion7(), b, null, "C").Value;

        Assert.Equal("group.cycle", a.MoveUnder(b, subtreeHeight: 3).Error.Code);
        Assert.Equal("group.cycle", a.MoveUnder(c, subtreeHeight: 3).Error.Code);
        Assert.Equal("group.cycle", b.MoveUnder(b, subtreeHeight: 2).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public void A_move_must_keep_the_scope_and_the_depth_and_a_group_can_return_to_the_top()
    {
        var unit = Guid.CreateVersion7();
        var inUnit = Root(unit, "U");
        var wide = Root(null, "W");
        var deepTarget = Chain(4);

        Assert.Equal("group.scope_mismatch", inUnit.MoveUnder(wide, subtreeHeight: 1).Error.Code);
        Assert.Equal("group.too_deep", Root(null, "M").MoveUnder(deepTarget, subtreeHeight: 2).Error.Code);
        Assert.Equal(5, Root(null, "N").MoveUnder(deepTarget, subtreeHeight: 1).Value.Depth);

        var child = Group.CreateChild(Guid.CreateVersion7(), wide, null, "Child").Value;
        var top = child.MoveToRoot(subtreeHeight: 1);
        Assert.Equal(1, top.Value.Depth);
        Assert.Null(top.Value.ParentId);
    }

    [Theory]
    [Trait("FR", "FR-ORG-003")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void A_name_must_not_be_blank_and_follows_the_rules_of_unit_names(string? name)
    {
        Assert.Equal("group.name_invalid", Group.CreateRoot(Guid.CreateVersion7(), null, name).Error.Code);
        Assert.Equal("group.name_invalid", Group.CreateRoot(Guid.CreateVersion7(), null, new string('a', 101)).Error.Code);
        Assert.Equal("Ops", Group.CreateRoot(Guid.CreateVersion7(), null, " Ops ").Value.Name);
        Assert.Equal("B", Root().Rename(" B ").Value.Name);
    }
}
