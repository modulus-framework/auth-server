using System.Text.RegularExpressions;

namespace Synvro.Architecture.Tests;

/// <summary>
/// Query-filter bypass detection (spike S3 E8, Constitution I). Organization-owned data may only be reached through the organization-aware
/// DbContext (EF query filter + RLS) and <c>IOrganizationQuery</c> (Dapper). Anything that skips the EF filter, writes raw SQL through EF,
/// or uses Dapper elsewhere is a violation unless the file is on the explicit, reviewed allow-list below.
/// Dependency-free by design: a text scan over comment-stripped source, backed by RLS as the second line of defence.
/// </summary>
internal static partial class OrganizationAccessRules
{
    /// <summary>Files (repo-relative, forward slashes, prefix match) allowed to bypass the filter. Adding an entry is a reviewed change.</summary>
    public static readonly string[] AllowList =
    [
        "src/BuildingBlocks/Synvro.BuildingBlocks.Infrastructure/Persistence/PlatformScope",
        "src/BuildingBlocks/Synvro.BuildingBlocks.Infrastructure/Persistence/OrganizationQuery",
        "src/BuildingBlocks/Synvro.BuildingBlocks.Infrastructure/Migrations/",
    ];

    [GeneratedRegex(@"\b(IgnoreQueryFilters|FromSql|FromSqlRaw|FromSqlInterpolated|ExecuteSql|ExecuteSqlRaw|ExecuteSqlInterpolated|SqlQuery|SqlQueryRaw)(Async)?\b")]
    private static partial Regex EfBypass();

    [GeneratedRegex(@"^\s*(global\s+)?using\s+Dapper\s*;|\bDapper\.SqlMapper\b", RegexOptions.Multiline)]
    private static partial Regex DapperUse();

    [GeneratedRegex(@"\bPlatformScope\b|SET\s+LOCAL\s+ROLE|SET\s+ROLE")]
    private static partial Regex PlatformScopeUse();

    [GeneratedRegex(@"//[^\r\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comments();

    public static IReadOnlyList<string> Scan(string relativePath, string source)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(source);
        var path = relativePath.Replace('\\', '/');
        if (AllowList.Any(a => path.StartsWith(a, StringComparison.Ordinal)))
        {
            return [];
        }

        var code = Comments().Replace(source, string.Empty);
        var violations = new List<string>();
        foreach (Match m in EfBypass().Matches(code))
        {
            violations.Add($"{path}: '{m.Value}' bypasses the organization query filter; use the organization-aware DbContext or IOrganizationQuery");
        }

        // PlatformScope (cross-organization access) may only be used by Infrastructure projects, never by Domain, Application, Api or Contracts (plan, spike S3 E7).
        if (PlatformScopeUse().IsMatch(code) && !path.Contains(".Infrastructure/", StringComparison.Ordinal))
        {
            violations.Add($"{path}: PlatformScope may only be used from Infrastructure projects");
        }

        if (DapperUse().IsMatch(code))
        {
            violations.Add($"{path}: Dapper is only allowed inside IOrganizationQuery (organization transaction helper)");
        }

        return violations;
    }
}
