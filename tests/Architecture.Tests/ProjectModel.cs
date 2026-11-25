using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Synvro.Architecture.Tests;

/// <summary>A project in the solution and what it references (parsed from its .csproj).</summary>
internal sealed record ProjectInfo(string Name, IReadOnlyList<string> ProjectReferences, IReadOnlyList<string> PackageReferences);

/// <summary>
/// Module boundary rules (ADR-001, Constitution VIII), enforced on project references so the build fails on a violation:
/// modules reference only other modules' Contracts; layer direction inside a module; building blocks never reference modules;
/// OpenIddict packages live only in the Protocol module's Infrastructure project.
/// </summary>
internal static partial class ArchitectureRules
{
    private const string OpenIddictOwner = "Synvro.Modules.Protocol.Infrastructure";
    private static readonly string[] SharedKernel = ["Synvro.BuildingBlocks.Domain", "Synvro.BuildingBlocks.Organizations"];

    [GeneratedRegex(@"^Synvro\.Modules\.(?<module>[A-Za-z0-9]+)\.(?<layer>Contracts|Domain|Application|Infrastructure|Api)$")]
    private static partial Regex ModuleProject();

    public static IReadOnlyList<string> Check(IReadOnlyList<ProjectInfo> projects)
    {
        var violations = new List<string>();
        foreach (var project in projects)
        {
            foreach (var reference in project.ProjectReferences)
            {
                var reason = ReferenceViolation(project.Name, reference);
                if (reason is not null)
                    violations.Add($"{project.Name} -> {reference}: {reason}");
            }

            foreach (var package in project.PackageReferences)
            {
                if (package.StartsWith("OpenIddict", StringComparison.OrdinalIgnoreCase) && project.Name != OpenIddictOwner)
                    violations.Add($"{project.Name} -> {package}: OpenIddict packages are allowed only in {OpenIddictOwner}");
            }
        }

        return violations;
    }

    private static string? ReferenceViolation(string from, string to)
    {
        if (to.StartsWith("Synvro.Host.", StringComparison.Ordinal))
            return "nothing may reference a host project";

        if (from.StartsWith("Synvro.Host.", StringComparison.Ordinal))
            return null; // hosts compose modules and building blocks

        if (from.StartsWith("Synvro.BuildingBlocks.", StringComparison.Ordinal))
            return BuildingBlockViolation(from, to);

        var source = ModuleProject().Match(from);
        if (!source.Success)
            return null; // not a module project (for example a tool project): no module rule applies

        var module = source.Groups["module"].Value;
        var layer = source.Groups["layer"].Value;
        var target = ModuleProject().Match(to);

        if (target.Success)
        {
            var sameModule = target.Groups["module"].Value == module;
            var targetLayer = target.Groups["layer"].Value;

            if (!sameModule)
                return targetLayer == "Contracts" ? null : "modules may reference another module's Contracts only";

            return IntraModuleAllowed(layer, targetLayer)
                ? null
                : $"layer {layer} must not reference layer {targetLayer} of the same module";
        }

        if (to.StartsWith("Synvro.BuildingBlocks.", StringComparison.Ordinal))
            return BuildingBlockAllowedForLayer(layer, to) ? null : $"layer {layer} must not reference {to}";

        return null; // external project references are not expected; ignore
    }

    private static bool IntraModuleAllowed(string from, string to) => (from, to) switch
    {
        ("Contracts", _) => false,
        ("Domain", _) => false,
        ("Application", "Domain" or "Contracts") => true,
        ("Infrastructure", "Application" or "Domain" or "Contracts") => true,
        ("Api", "Application" or "Contracts") => true,
        _ => false,
    };

    private static bool BuildingBlockAllowedForLayer(string layer, string buildingBlock) => layer switch
    {
        "Contracts" or "Domain" => SharedKernel.Contains(buildingBlock),
        "Application" or "Api" => buildingBlock is not "Synvro.BuildingBlocks.Infrastructure",
        _ => true, // Infrastructure may use every building block
    };

    private static string? BuildingBlockViolation(string from, string to)
    {
        if (to.StartsWith("Synvro.Modules.", StringComparison.Ordinal))
            return "building blocks must not reference modules";

        var allowed = from switch
        {
            "Synvro.BuildingBlocks.Domain" => Array.Empty<string>(),
            "Synvro.BuildingBlocks.Organizations" => ["Synvro.BuildingBlocks.Domain"],
            "Synvro.BuildingBlocks.Application" => ["Synvro.BuildingBlocks.Domain", "Synvro.BuildingBlocks.Organizations"],
            "Synvro.BuildingBlocks.Infrastructure" => ["Synvro.BuildingBlocks.Domain", "Synvro.BuildingBlocks.Organizations", "Synvro.BuildingBlocks.Application", "Synvro.BuildingBlocks.Observability", "Synvro.BuildingBlocks.Web"],
            "Synvro.BuildingBlocks.Observability" => ["Synvro.BuildingBlocks.Domain", "Synvro.BuildingBlocks.Organizations"],
            "Synvro.BuildingBlocks.Web" => ["Synvro.BuildingBlocks.Domain"],
            _ => null,
        };

        return allowed is null || allowed.Contains(to) ? null : $"{from} must not reference {to}";
    }
}

internal static class ProjectLoader
{
    public static IReadOnlyList<ProjectInfo> LoadFrom(string rootDirectory)
    {
        var projects = new List<ProjectInfo>();
        foreach (var file in Directory.EnumerateFiles(rootDirectory, "*.csproj", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                continue;

            var xml = XDocument.Load(file);
            var projectRefs = xml.Descendants("ProjectReference")
                .Select(e => (string?)e.Attribute("Include"))
                .Where(i => i is not null)
                .Select(i => Path.GetFileNameWithoutExtension(i!.Replace('\\', '/')))
                .ToList();
            var packageRefs = xml.Descendants("PackageReference")
                .Select(e => (string?)e.Attribute("Include"))
                .Where(i => i is not null)
                .Select(i => i!)
                .ToList();
            projects.Add(new ProjectInfo(Path.GetFileNameWithoutExtension(file), projectRefs, packageRefs));
        }

        return projects;
    }
}
