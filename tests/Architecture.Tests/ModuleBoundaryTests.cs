namespace Synvro.Architecture.Tests;

public class ModuleBoundaryTests
{
    private static ProjectInfo P(string name, string[]? projects = null, string[]? packages = null) =>
        new(name, projects ?? [], packages ?? []);

    // --- AS-FND-01: a module referencing another module's Domain fails the build, naming the reference.
    [Fact]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void Module_referencing_another_modules_Domain_is_reported_with_the_offending_reference()
    {
        var violations = ArchitectureRules.Check(
        [
            P("Synvro.Modules.Users.Contracts"),
            P("Synvro.Modules.Users.Domain"),
            P("Synvro.Modules.Orders.Application", ["Synvro.Modules.Users.Domain"]),
        ]);

        Assert.Contains(violations, v => v.Contains("Synvro.Modules.Orders.Application") && v.Contains("Synvro.Modules.Users.Domain"));
    }

    [Fact]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void Module_may_reference_another_modules_Contracts()
    {
        var violations = ArchitectureRules.Check(
        [
            P("Synvro.Modules.Users.Contracts"),
            P("Synvro.Modules.Orders.Application", ["Synvro.Modules.Users.Contracts", "Synvro.BuildingBlocks.Application"]),
        ]);

        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("Synvro.Modules.Users.Domain", "Synvro.Modules.Users.Application")]
    [InlineData("Synvro.Modules.Users.Domain", "Synvro.Modules.Users.Infrastructure")]
    [InlineData("Synvro.Modules.Users.Application", "Synvro.Modules.Users.Infrastructure")]
    [InlineData("Synvro.Modules.Users.Contracts", "Synvro.Modules.Users.Domain")]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void Layer_direction_is_enforced_inside_a_module(string from, string to)
    {
        var violations = ArchitectureRules.Check([P(from, [to]), P(to)]);

        Assert.Contains(violations, v => v.Contains(from) && v.Contains(to));
    }

    [Fact]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void BuildingBlocks_must_not_reference_modules()
    {
        var violations = ArchitectureRules.Check(
        [
            P("Synvro.BuildingBlocks.Application", ["Synvro.Modules.Users.Contracts"]),
            P("Synvro.Modules.Users.Contracts"),
        ]);

        Assert.Contains(violations, v => v.Contains("Synvro.BuildingBlocks.Application") && v.Contains("Synvro.Modules.Users.Contracts"));
    }

    [Fact]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void OpenIddict_is_only_allowed_in_the_Protocol_Infrastructure_project()
    {
        var bad = ArchitectureRules.Check([P("Synvro.Modules.Users.Infrastructure", packages: ["OpenIddict.Server"])]);
        var good = ArchitectureRules.Check([P("Synvro.Modules.Protocol.Infrastructure", packages: ["OpenIddict.Server", "OpenIddict.EntityFrameworkCore"])]);

        Assert.Contains(bad, v => v.Contains("Synvro.Modules.Users.Infrastructure") && v.Contains("OpenIddict.Server"));
        Assert.Empty(good);
    }

    [Fact]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void Hosts_may_reference_module_projects_to_compose_them()
    {
        var violations = ArchitectureRules.Check(
        [
            P("Synvro.Host.Web", ["Synvro.Modules.Users.Api", "Synvro.Modules.Users.Infrastructure", "Synvro.BuildingBlocks.Infrastructure"]),
            P("Synvro.Modules.Users.Api"),
            P("Synvro.Modules.Users.Infrastructure"),
        ]);

        Assert.Empty(violations);
    }

    // The real solution must satisfy its own rules (the build fails on a boundary violation).
    [Fact]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void The_real_solution_has_no_boundary_violations()
    {
        var root = RepositoryRoot.Find();
        var projects = ProjectLoader.LoadFrom(Path.Combine(root, "src"));

        Assert.NotEmpty(projects);
        Assert.Empty(ArchitectureRules.Check(projects));
    }
}

internal static class RepositoryRoot
{
    public static string Find()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Synvro.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Synvro.slnx not found above the test output directory.");
    }
}
