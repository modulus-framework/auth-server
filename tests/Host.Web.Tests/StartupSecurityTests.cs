using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Configuration;

namespace Synvro.Host.Web.Tests;

/// <summary>FR-FND-005, AS-FND-12 and AS-FND-13: what a host refuses besides unusable keys. The published values are read from the repository, so a new one cannot be published unnoticed.</summary>
public sealed partial class StartupSecurityTests
{
    private static readonly string Repository = FindRepository();

    private static string FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "Synvro.slnx")))
        {
            directory = directory.Parent!;
        }

        return directory.FullName;
    }

    [GeneratedRegex(@"^(NOTIFICATIONS_PAYLOAD_KEY|NOTIFICATIONS_RECIPIENT_SALT|APPLICATIONS_SECRET_PEPPER|MFA_SECRET_KEY|OPENBAO_DEV_TOKEN|OPENBAO_WEB_SECRET_ID|OPENBAO_WORKER_SECRET_ID|[A-Z_]*PASSWORD)=(\S+)", RegexOptions.Multiline)]
    private static partial Regex ExampleSecret();

    [GeneratedRegex(@"\$\{(?:OPENBAO_[A-Z_]+|CONSOLE_SESSION_KEY):-([^}]+)\}")]
    private static partial Regex ComposeDefault();

    public static TheoryData<string> Published()
    {
        var compose = File.ReadAllText(Path.Combine(Repository, "deploy", "compose", "compose.yaml")) + File.ReadAllText(Path.Combine(Repository, "deploy", "compose", "compose.console.yaml"));
        var values = ExampleSecret().Matches(File.ReadAllText(Path.Combine(Repository, "deploy", "compose", ".env.example"))).Select(m => m.Groups[2].Value)
            .Concat(ComposeDefault().Matches(compose).Select(m => m.Groups[1].Value))
            .Distinct(StringComparer.Ordinal).ToList();
        Assert.True(values.Count >= 12, "expected the published keys and credentials to be found");
        return [.. values];
    }

    private static IConfiguration Settings(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-12")]
    [MemberData(nameof(Published))]
    public void Every_published_value_is_refused_wherever_it_is_configured(string value)
    {
        foreach (var setting in new[] { "Mfa:SecretKey", "Notifications:RetiredPayloadKeys:2", "OpenBao:SecretId" })
        {
            var error = Assert.Throws<InvalidOperationException>(() => StartupSecurity.Check(Settings((setting, " " + value + " ")), development: true));
            Assert.Contains(setting, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-12")]
    public void A_published_key_written_another_way_is_still_that_key()
    {
        const string Published = "ZGV2LW9ubHktbWZhLXNlYWxpbmcta2V5LTAxMjM0NSE=";
        var spaced = Published[..8] + " \n" + Published[8..];

        Assert.Throws<InvalidOperationException>(() => StartupSecurity.Check(Settings(("Mfa:SecretKey", spaced)), development: false));
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-12")]
    [InlineData("true", null, true)]
    [InlineData("true", "platform.auth.localhost", true)]
    [InlineData("true", "localhost", true)]
    [InlineData("true", "auth.example.com", false)]
    [InlineData("true", "auth.localhost.example.com", false)]
    [InlineData("true", "notlocalhost", false)]
    [InlineData("false", "platform.auth.localhost", false)]
    [InlineData(null, null, false)]
    public void Published_keys_need_the_allowance_and_a_localhost_platform_host(string? allow, string? hostname, bool starts)
    {
        var values = new List<(string, string)> { ("Mfa:SecretKey", "ZGV2LW9ubHktbWZhLXNlYWxpbmcta2V5LTAxMjM0NSE=") };
        if (allow is not null)
        {
            values.Add(("Security:AllowPublishedDevelopmentKeys", allow));
        }

        if (hostname is not null)
        {
            values.Add(("Platform:Hostname", hostname));
        }

        var error = Record.Exception(() => StartupSecurity.Check(Settings([.. values]), development: false));

        Assert.Equal(starts, error is null);
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-12")]
    [InlineData("Database:ConnectionString", "Host=db;Username=synvro_app;Password=dev-app-password")]
    [InlineData("Database:RetentionConnectionString", "Host=db;pwd=dev-retention-password;Username=synvro_retention")]
    [InlineData("Database:MigratorConnectionString", "Host=db;PASSWORD = 'dev-migrator-password' ;Username=synvro_migrator")]
    [InlineData("Database:ConnectionString", "Host=db;Password=\"change-me\";Username=synvro_app")]
    [InlineData("ConnectionStrings:Other", "Host=db;Password=change-me")]
    public void A_published_password_inside_a_connection_string_is_refused(string setting, string connectionString)
    {
        var error = Assert.Throws<InvalidOperationException>(() => StartupSecurity.Check(Settings((setting, connectionString)), development: false));

        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("dev-", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("change-me", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-12")]
    [InlineData("Host=db;Username=synvro_app;Password=dev-app-password-but-longer")]
    [InlineData("Host=dev-app-password;Username=synvro_app;Password=9f2c1e")]
    [InlineData("Host=db;Username=synvro_app")]
    [InlineData("not a connection string; password")]
    public void Another_password_is_not_taken_for_a_published_one(string connectionString) =>
        StartupSecurity.Check(Settings(("Database:ConnectionString", connectionString)), development: false);

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-13")]
    public void A_plain_openbao_token_is_accepted_in_development_only()
    {
        var settings = Settings(("OpenBao:Token", "an-operators-token"));

        StartupSecurity.Check(settings, development: true);
        var error = Assert.Throws<InvalidOperationException>(() => StartupSecurity.Check(settings, development: false));

        Assert.Contains("OpenBao:Token", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("an-operators-token", error.Message, StringComparison.Ordinal);
    }
}
