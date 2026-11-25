namespace Synvro.Architecture.Tests;

public class OrganizationAccessTests
{
    public static TheoryData<string> BadSnippets() =>
    [
        "var x = db.Users.IgnoreQueryFilters().ToList();",
        "db.Users.FromSqlRaw(\"select * from users\")",
        "db.Users.FromSql($\"select * from users where id = {id}\")",
        "db.Users.FromSqlInterpolated($\"select 1\")",
        "await db.Database.ExecuteSqlRawAsync(\"delete from users\");",
        "await db.Database.ExecuteSqlAsync($\"delete from users\");",
        "db.Database.SqlQueryRaw<int>(\"select 1\")",
        "db.Database.SqlQuery<int>($\"select 1\")",
        "using Dapper;\nclass R { }",
        "global using Dapper;",
        "var r = Dapper.SqlMapper.Query<int>(c, \"select 1\");",
        "q.Where(x => x.A).IgnoreQueryFilters<User>()",
    ];

    public static TheoryData<string> GoodSnippets() =>
    [
        "var users = await db.Users.Where(u => u.Name == name).ToListAsync();",
        "// we never call IgnoreQueryFilters here",
        "/* FromSqlRaw is forbidden */ var x = 1;",
        "var rows = await organizationQuery.QueryAsync<User>(\"select 1\");",
        "public sealed class IgnoreQueryFiltersPolicyNote { }",
        "var dapperLike = new DapperLikeThing();",
        "using Microsoft.EntityFrameworkCore;",
        "db.Database.BeginTransactionAsync();",
        "var s = nameof(db.Users);",
        "await db.SaveChangesAsync();",
    ];

    // Corpus (S3-plan E8: 10+ good and bad snippets): every bad snippet is reported, every good snippet passes.
    [Theory]
    [MemberData(nameof(BadSnippets))]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void Bypass_snippets_are_reported(string snippet) =>
        Assert.NotEmpty(OrganizationAccessRules.Scan("src/Modules/Users/Foo.cs", snippet));

    [Theory]
    [MemberData(nameof(GoodSnippets))]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void Clean_snippets_pass(string snippet) =>
        Assert.Empty(OrganizationAccessRules.Scan("src/Modules/Users/Foo.cs", snippet));

    // PlatformScope is reachable only from Infrastructure projects (FR-RLM-004 / plan section 5).
    [Theory]
    [InlineData("src/Modules/OrganizationTenancy/Synvro.Modules.OrganizationTenancy.Infrastructure/OrganizationRepository.cs", false)]
    [InlineData("src/BuildingBlocks/Synvro.BuildingBlocks.Infrastructure/Persistence/NpgsqlUnitOfWork.cs", false)]
    [InlineData("src/Modules/OrganizationTenancy/Synvro.Modules.OrganizationTenancy.Application/Create/CreateOrganization.cs", true)]
    [InlineData("src/Modules/OrganizationTenancy/Synvro.Modules.OrganizationTenancy.Api/Endpoints.cs", true)]
    [InlineData("src/Modules/OrganizationTenancy/Synvro.Modules.OrganizationTenancy.Domain/Organization.cs", true)]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void PlatformScope_is_used_only_from_Infrastructure_projects(string path, bool violation)
    {
        var result = OrganizationAccessRules.Scan(path, "class X { PlatformScope scope; }");

        Assert.Equal(violation, result.Count > 0);
    }

    [Fact]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void Allow_listed_files_may_bypass_and_nothing_else_may()
    {
        const string Bypass = "db.Users.IgnoreQueryFilters();";
        Assert.Empty(OrganizationAccessRules.Scan("src/BuildingBlocks/Synvro.BuildingBlocks.Infrastructure/Persistence/PlatformScope.cs", Bypass));
        Assert.Empty(OrganizationAccessRules.Scan("src/BuildingBlocks/Synvro.BuildingBlocks.Infrastructure/Migrations/001_init.cs", Bypass));
        Assert.NotEmpty(OrganizationAccessRules.Scan("src/BuildingBlocks/Synvro.BuildingBlocks.Infrastructure/Persistence/OtherRepository.cs", Bypass));
    }

    // The repository itself: no source file under src/ bypasses the organization filter outside the allow-list.
    [Fact]
    [Trait("FR", "FR-FND-001")]
    [Trait("AS", "AS-FND-01")]
    public void Source_tree_has_no_organization_filter_bypass()
    {
        var root = RepoRoot();
        var violations = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => OrganizationAccessRules.Scan(Path.GetRelativePath(root, f), File.ReadAllText(f)))
            .ToList();

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Synvro.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("Synvro.slnx not found");
    }
}
