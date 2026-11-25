using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Synvro.Gates;

/// <summary>
/// Licence gate (FR-FND-007, ADR-014): every package in <c>Directory.Packages.props</c> needs an inventory row with a
/// matching locked version and an allow-listed licence (docs/compliance/license-policy.md).
/// </summary>
public static partial class LicenseGate
{
    public static readonly IReadOnlySet<string> DefaultAllowList = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "MIT", "MIT-0", "Apache-2.0", "BSD-2-Clause", "BSD-3-Clause", "ISC", "PostgreSQL", "0BSD", "Unlicense", "CC0", "CC0-1.0", "Python-2.0", "BlueOak-1.0.0", "MPL-2.0",
    };

    private sealed record Row(string Name, string Licence, string Version);

    [GeneratedRegex(@"\s*\([^)]*\)")]
    private static partial Regex Parenthesised();

    /// <summary>
    /// npm licence gate: every package in <c>web/package-lock.json</c> (direct and transitive) must declare
    /// a licence on the allow-list (web/README.md; the NuGet gate does not cover npm).
    /// </summary>
    public static IReadOnlyList<string> CheckNpm(string packageLockJson, IReadOnlySet<string> allowList)
    {
        ArgumentNullException.ThrowIfNull(packageLockJson);
        ArgumentNullException.ThrowIfNull(allowList);

        var lockfile = System.Text.Json.JsonDocument.Parse(packageLockJson);
        var violations = new List<string>();
        foreach (var property in lockfile.RootElement.GetProperty("packages").EnumerateObject())
        {
            var name = property.Name;
            if (name.Length == 0 || !name.StartsWith("node_modules/", StringComparison.Ordinal))
            {
                continue;
            }

            var package = property.Value;
            if (package.TryGetProperty("link", out var link) && link.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                // First-party workspace package (@synvro/*); its licence is governed by the product licence.
                continue;
            }

            var version = package.TryGetProperty("version", out var v) ? v.GetString() ?? string.Empty : string.Empty;
            if (!package.TryGetProperty("license", out var licenceElement) || licenceElement.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                violations.Add($"npm package {name} {version} declares no licence — verify it manually before use.");
                continue;
            }

            // SPDX expressions like "(MIT OR Apache-2.0)": pass when any listed id is allowed.
            var licences = licenceElement.GetString()!
                .Split(['(', ')', ' ', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(id => !string.Equals(id, "OR", StringComparison.OrdinalIgnoreCase) && !string.Equals(id, "AND", StringComparison.OrdinalIgnoreCase));
            if (!licences.Any(allowList.Contains))
            {
                violations.Add($"npm package {name} (licence {licenceElement.GetString()}) is not on the licence allow-list.");
            }
        }

        return violations;
    }

    public static IReadOnlyList<string> Check(string packagesProps, string inventoryMarkdown, IReadOnlySet<string> allowList)
    {
        ArgumentNullException.ThrowIfNull(packagesProps);
        ArgumentNullException.ThrowIfNull(inventoryMarkdown);
        ArgumentNullException.ThrowIfNull(allowList);

        var rows = ParseInventory(inventoryMarkdown);
        var violations = new List<string>();
        foreach (var package in XDocument.Parse(packagesProps).Descendants("PackageVersion"))
        {
            var id = (string?)package.Attribute("Include") ?? string.Empty;
            var version = (string?)package.Attribute("Version") ?? string.Empty;
            var row = Find(rows, id);
            if (row is null)
            {
                violations.Add($"Package {id} {version} has no entry in the dependency inventory (docs/compliance/dependency-inventory.md).");
                continue;
            }

            var licences = row.Licence.Split(['/', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Normalise).ToList();
            if (!licences.Any(allowList.Contains))
            {
                violations.Add($"Package {id} (licence {row.Licence}) is not on the licence allow-list.");
            }

            if (string.IsNullOrWhiteSpace(row.Version))
            {
                violations.Add($"Package {id} has no locked version recorded in the inventory.");
            }
            else if (!string.Equals(row.Version, version, StringComparison.Ordinal))
            {
                violations.Add($"Package {id} version {version} does not match the inventory ({row.Version}).");
            }
        }

        return violations;
    }

    private static Row? Find(List<Row> rows, string id)
    {
        var exact = rows.FirstOrDefault(r => string.Equals(Parenthesised().Replace(r.Name, string.Empty).Trim(), id, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        return rows.FirstOrDefault(r => r.Name.Replace("(", string.Empty, StringComparison.Ordinal).Replace(")", string.Empty, StringComparison.Ordinal)
            .Contains(id, StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalise(string licence)
    {
        var text = Parenthesised().Replace(licence, string.Empty).Trim();
        return text.Equals("PostgreSQL licence", StringComparison.OrdinalIgnoreCase) ? "PostgreSQL" : text;
    }

    private static List<Row> ParseInventory(string markdown)
    {
        var rows = new List<Row>();
        foreach (var line in markdown.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('|')))
        {
            var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            if (cells.Length < 5 || cells[0].StartsWith("---", StringComparison.Ordinal) || cells[0].StartsWith("Component", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            rows.Add(new Row(cells[0], cells[2], cells[4]));
        }

        return rows;
    }
}
