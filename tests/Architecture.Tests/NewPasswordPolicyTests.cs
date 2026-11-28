namespace Synvro.Architecture.Tests;

/// <summary>
/// FR-USR-003: the basic password rules are applied through <c>NewPasswordPolicy</c>, which also searches the breached list. A path that called the basic rules itself would accept a
/// breached password.
/// </summary>
public sealed class NewPasswordPolicyTests
{
    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    public void Only_NewPasswordPolicy_applies_the_basic_password_rules_on_their_own()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Synvro.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var callers = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"(?<!New)PasswordPolicy\.Check\("))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Equal(["NewPasswords.cs"], callers);
    }
}
