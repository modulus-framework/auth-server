using System.Text.RegularExpressions;

namespace Synvro.Host.Web.Tests;

/// <summary>
/// The development Compose stack must give the hosts every secret setting they need. Tests elsewhere pass their own keys, so a setting missing here shows only in the running stack
/// (it did: without <c>Mfa:SecretKey</c> every authenticator enrolment answered 500).
/// </summary>
public sealed partial class ComposeConfigurationTests
{
    private static string Read(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Synvro.slnx")))
        {
            directory = directory.Parent;
        }

        return File.ReadAllText(Path.Combine(directory?.FullName ?? throw new InvalidOperationException("repository root not found"), "deploy", "compose", name));
    }

    private static Dictionary<string, string> Example() => Read(".env.example")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(l => !l.StartsWith('#') && l.Contains('=', StringComparison.Ordinal))
        .Select(l => l.Split('=', 2))
        .ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);

    [Fact]
    [Trait("FR", "FR-FND-008")]
    [Trait("FR", "FR-MFA-001")]
    public void The_stack_seals_authenticator_secrets_with_a_32_byte_key()
    {
        Assert.Contains("SYNVRO_Mfa__SecretKey: ${MFA_SECRET_KEY}", Read("compose.yaml"), StringComparison.Ordinal);
        Assert.Equal(32, Convert.FromBase64String(Example()["MFA_SECRET_KEY"]).Length);
    }

    [Fact]
    [Trait("FR", "FR-FND-008")]
    public void Every_variable_the_compose_file_requires_has_a_development_value()
    {
        var example = Example();
        var required = Variable().Matches(Read("compose.yaml")).Select(m => m.Groups[1].Value).Distinct().ToList();

        Assert.NotEmpty(required);
        Assert.DoesNotContain(required, v => !example.ContainsKey(v));
    }

    /// <summary><c>${NAME}</c> without a default.</summary>
    [GeneratedRegex(@"\$\{([A-Z0-9_]+)\}")]
    private static partial Regex Variable();
}
