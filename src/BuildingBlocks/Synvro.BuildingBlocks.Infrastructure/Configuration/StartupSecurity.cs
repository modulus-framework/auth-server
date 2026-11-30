using System.Data.Common;
using Microsoft.Extensions.Configuration;

namespace Synvro.BuildingBlocks.Infrastructure.Configuration;

/// <summary>
/// What a host refuses to start with, besides missing or unusable keys (FR-FND-005): the keys and credentials this repository publishes for the development stack, and a plain OpenBao
/// token outside Development. Messages name the setting and never its value.
/// </summary>
public static class StartupSecurity
{
    public const string AllowPublishedKeysSetting = "Security:AllowPublishedDevelopmentKeys";

    private const string DefaultPlatformHostname = "platform.auth.localhost";

    // Everything in deploy/compose/.env.example and compose.yaml that protects data or signs in to OpenBao. A test reads those files and fails when one is missing here.
    private static readonly string[] Published =
    [
        "ZGV2LW9ubHktbm90aWZpY2F0aW9ucy1wYXlsb2FkLWs=",
        "ZGV2LW9ubHktc2FsdC0wMDAx",
        "ZGV2LW9ubHktY2xpZW50LXNlY3JldC1wZXBwZXItMDEyMzQ1Ng==",
        "ZGV2LW9ubHktbWZhLXNlYWxpbmcta2V5LTAxMjM0NSE=",
        "ZGV2LW9ubHktY29uc29sZS1zZXNzaW9uLWtleS0wMSE=",
        "dev-only-root-token",
        "dev-only-web-secret-id",
        "dev-only-worker-secret-id",
    ];

    // The development database and Valkey passwords of .env.example, and the one the first migration gives a role that was given none. Only a whole value, or a whole password inside a
    // connection string, counts. They are not keys, so they are not compared as base64.
    private static readonly string[] PublishedPasswords =
    [
        "dev-migrator-password",
        "dev-app-password",
        "dev-retention-password",
        "dev-valkey-password",
        "change-me",
    ];

    private static readonly string[] PasswordKeywords = ["Password", "Pwd"];

    public static void Check(IConfiguration configuration, bool development)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!PublishedValuesAllowed(configuration))
        {
            foreach (var (setting, value) in configuration.AsEnumerable())
            {
                if (value is not null && (IsPublished(value) || IsPublishedPassword(value) || HoldsPublishedPassword(value)))
                {
                    throw new InvalidOperationException(
                        $"Setting '{setting}' holds a value published for the development stack, so anyone can read it. Generate your own. (Only a development stack on a localhost platform host may set '{AllowPublishedKeysSetting}'.)");
                }
            }
        }

        if (!development && !string.IsNullOrWhiteSpace(configuration["OpenBao:Token"]))
        {
            throw new InvalidOperationException("Setting 'OpenBao:Token' is accepted in Development only. Give the service its own AppRole: 'OpenBao:RoleId' and 'OpenBao:SecretId'.");
        }
    }

    /// <summary>Two conditions, so that copying the development settings to a real installation is not enough: a real one has a real platform host name.</summary>
    private static bool PublishedValuesAllowed(IConfiguration configuration)
    {
        var host = configuration["Platform:Hostname"] ?? DefaultPlatformHostname;
        return bool.TryParse(configuration[AllowPublishedKeysSetting], out var allowed) && allowed
            && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPublished(string value)
    {
        var text = value.Trim();
        if (Published.Contains(text, StringComparer.Ordinal))
        {
            return true;
        }

        // The same key bytes written another way (base64 decoding ignores white space) are the same published key.
        return Decode(text) is { Length: >= 16 } bytes && Published.Any(p => Decode(p) is { } known && bytes.AsSpan().SequenceEqual(known));
    }

    private static bool IsPublishedPassword(string value) => PublishedPasswords.Contains(value.Trim(), StringComparer.Ordinal);

    private static bool HoldsPublishedPassword(string value)
    {
        if (!value.Contains('=', StringComparison.Ordinal))
        {
            return false;
        }

        var parts = new DbConnectionStringBuilder();
        try
        {
            parts.ConnectionString = value;
        }
        catch (ArgumentException)
        {
            // Not a connection string. Whatever reads this setting judges it.
            return false;
        }

        return PasswordKeywords.Any(keyword => parts.TryGetValue(keyword, out var password) && password is string text && IsPublishedPassword(text));
    }

    private static byte[]? Decode(string value)
    {
        var buffer = new byte[value.Length];
        return Convert.TryFromBase64String(value, buffer, out var written) ? buffer[..written] : null;
    }
}
