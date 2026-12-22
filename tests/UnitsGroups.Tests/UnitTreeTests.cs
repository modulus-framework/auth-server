using Synvro.Modules.UnitsGroups.Domain;

namespace Synvro.Modules.UnitsGroups.Tests;

/// <summary>FR-ORG-001, AS-ORG-01: the unit hierarchy is at most 5 levels deep and has no cycle.</summary>
public class UnitTreeTests
{
    private static Unit Root(string name = "Engineering") => Unit.CreateRoot(Guid.CreateVersion7(), name).Value;

    private static Unit Chain(int levels)
    {
        var unit = Root("L1");
        for (var level = 2; level <= levels; level++)
        {
            unit = Unit.CreateChild(Guid.CreateVersion7(), unit, "L" + level).Value;
        }

        return unit;
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-01")]
    public void A_root_is_level_one_and_a_child_is_one_deeper_with_the_path_of_its_parent()
    {
        var root = Root();
        var child = Unit.CreateChild(Guid.CreateVersion7(), root, "Platform").Value;

        Assert.Equal(1, root.Depth);
        Assert.Null(root.ParentId);
        Assert.Equal($"/{root.Id}/", root.Path);
        Assert.Equal(2, child.Depth);
        Assert.Equal(root.Id, child.ParentId);
        Assert.Equal($"/{root.Id}/{child.Id}/", child.Path);
        Assert.Equal(UnitStatus.Active, child.Status);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-01")]
    public void A_fifth_level_is_allowed_and_a_sixth_is_refused()
    {
        var fifth = Chain(5);
        var sixth = Unit.CreateChild(Guid.CreateVersion7(), fifth, "L6");

        Assert.Equal(5, fifth.Depth);
        Assert.True(sixth.IsFailure);
        Assert.Equal("unit.too_deep", sixth.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-01")]
    public void A_unit_cannot_be_moved_under_itself_or_under_one_of_its_descendants()
    {
        var root = Root();
        var child = Unit.CreateChild(Guid.CreateVersion7(), root, "A").Value;
        var grandchild = Unit.CreateChild(Guid.CreateVersion7(), child, "B").Value;

        foreach (var target in new[] { root with { }, grandchild })
        {
            var moved = root.MoveUnder(target, subtreeHeight: 3);
            Assert.True(moved.IsFailure);
            Assert.Equal("unit.cycle", moved.Error.Code);
        }

        Assert.Equal("unit.cycle", child.MoveUnder(child, subtreeHeight: 2).Error.Code);
        Assert.Equal("unit.cycle", child.MoveUnder(grandchild, subtreeHeight: 2).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-01")]
    public void A_move_is_refused_when_the_deepest_unit_below_would_pass_level_five_and_allowed_when_it_would_reach_it()
    {
        var target = Chain(3);              // level 3
        var mover = Root("Other");          // a subtree of height 3 (itself and two levels below it)

        var tooDeep = mover.MoveUnder(target, subtreeHeight: 3); // would end on level 6
        var fits = mover.MoveUnder(target, subtreeHeight: 2);    // ends on level 5

        Assert.Equal("unit.too_deep", tooDeep.Error.Code);
        Assert.True(fits.IsSuccess);
        Assert.Equal(4, fits.Value.Depth);
        Assert.Equal(target.Id, fits.Value.ParentId);
        Assert.Equal(target.Path + mover.Id + "/", fits.Value.Path);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public void A_unit_can_become_a_root_again()
    {
        var root = Root();
        var child = Unit.CreateChild(Guid.CreateVersion7(), root, "A").Value;

        var moved = child.MoveToRoot(subtreeHeight: 1);

        Assert.True(moved.IsSuccess);
        Assert.Equal(1, moved.Value.Depth);
        Assert.Null(moved.Value.ParentId);
        Assert.Equal($"/{child.Id}/", moved.Value.Path);
    }

    [Theory]
    [Trait("FR", "FR-ORG-001")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void A_name_must_not_be_blank(string? name)
    {
        var created = Unit.CreateRoot(Guid.CreateVersion7(), name);

        Assert.True(created.IsFailure);
        Assert.Equal("unit.name_invalid", created.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public void A_name_is_trimmed_limited_to_100_characters_and_free_of_control_characters()
    {
        Assert.Equal("Sales", Unit.CreateRoot(Guid.CreateVersion7(), "  Sales  ").Value.Name);
        Assert.True(Unit.CreateRoot(Guid.CreateVersion7(), new string('a', 100)).IsSuccess);
        Assert.Equal("unit.name_invalid", Unit.CreateRoot(Guid.CreateVersion7(), new string('a', 101)).Error.Code);
        Assert.Equal("unit.name_invalid", Unit.CreateRoot(Guid.CreateVersion7(), "Sa\nles").Error.Code);
        Assert.Equal("unit.name_invalid", Unit.CreateRoot(Guid.CreateVersion7(), "Sa\u0000les").Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public void A_unit_is_disabled_and_enabled_again_and_rename_keeps_everything_else()
    {
        var unit = Unit.CreateChild(Guid.CreateVersion7(), Root(), "A").Value;

        var disabled = unit.Disable();
        var renamed = disabled.Rename("  B ").Value;

        Assert.Equal(UnitStatus.Disabled, disabled.Status);
        Assert.Equal("B", renamed.Name);
        Assert.Equal(unit.Path, renamed.Path);
        Assert.Equal(UnitStatus.Disabled, renamed.Status);
        Assert.Equal(UnitStatus.Active, renamed.Enable().Status);
        Assert.Equal("unit.name_invalid", unit.Rename("").Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public void A_child_cannot_be_added_below_a_disabled_unit()
    {
        var parent = Root().Disable();

        var child = Unit.CreateChild(Guid.CreateVersion7(), parent, "A");

        Assert.True(child.IsFailure);
        Assert.Equal("unit.disabled", child.Error.Code);
    }
}
