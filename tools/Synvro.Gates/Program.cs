using Synvro.Gates;

// Usage:
//   dotnet run --project tools/Synvro.Gates -- license [propsFile inventoryFile]
//   dotnet run --project tools/Synvro.Gates -- license-npm [packageLockFile]
//   dotnet run --project tools/Synvro.Gates -- openapi-diff <oldFile> <newFile>
//   dotnet run --project tools/Synvro.Gates -- openapi-diff-dir <oldDir> <newDir>   (every specs/*/contracts/openapi.yaml)
// Exit code 1 means the gate failed.
var command = args.Length > 0 ? args[0] : string.Empty;
IReadOnlyList<string> violations;

switch (command)
{
    case "license":
        var props = args.Length > 2 ? args[1] : "Directory.Packages.props";
        var inventory = args.Length > 2 ? args[2] : "docs/compliance/dependency-inventory.md";
        violations = LicenseGate.Check(File.ReadAllText(props), File.ReadAllText(inventory), LicenseGate.DefaultAllowList);
        break;
    case "license-npm":
        var npmLock = args.Length > 2 ? args[1] : "web/package-lock.json";
        violations = LicenseGate.CheckNpm(File.ReadAllText(npmLock), LicenseGate.DefaultAllowList);
        break;
    case "openapi-diff" when args.Length == 3:
        violations = OpenApiDiff.FindBreakingChanges(File.ReadAllText(args[1]), File.ReadAllText(args[2]));
        break;
    case "openapi-diff-dir" when args.Length == 3:
        var all = new List<string>();
        foreach (var oldFile in Directory.EnumerateFiles(args[1], "openapi.yaml", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(args[1], oldFile);
            var newFile = Path.Combine(args[2], relative);
            if (!File.Exists(newFile))
            {
                all.Add($"{relative}: contract file was removed.");
                continue;
            }

            all.AddRange(OpenApiDiff.FindBreakingChanges(File.ReadAllText(oldFile), File.ReadAllText(newFile)).Select(v => $"{relative}: {v}"));
        }

        violations = all;
        break;
    default:
        Console.Error.WriteLine("Usage: license [props inventory] | license-npm [lock] | openapi-diff <old> <new> | openapi-diff-dir <oldDir> <newDir>");
        return 2;
}

foreach (var violation in violations)
{
    Console.Error.WriteLine($"GATE FAILED: {violation}");
}

Console.WriteLine(violations.Count == 0 ? "OK" : $"{violations.Count} violation(s)");
return violations.Count == 0 ? 0 : 1;
