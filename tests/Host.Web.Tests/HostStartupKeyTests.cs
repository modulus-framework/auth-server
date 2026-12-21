using System.Diagnostics;
using System.Reflection;

namespace Synvro.Host.Web.Tests;

/// <summary>
/// FR-FND-005, AS-FND-11: the real web host and worker, started as processes, refuse to run with a mandatory key that is missing, not base64 or of the wrong size. The message names the
/// setting and never shows its value. No database is needed: keys are checked before anything connects.
/// </summary>
public sealed class HostStartupKeyTests
{
    private const string Web = "Synvro.Host.Web";
    private const string Worker = "Synvro.Host.Worker";

    private static string Key(int bytes, byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, bytes).ToArray());

    private static Dictionary<string, string> Valid() => new(StringComparer.Ordinal)
    {
        ["Mfa__SecretKey"] = Key(32, 11),
        ["Applications__SecretPepper"] = Key(32, 12),
        ["Notifications__PayloadKey"] = Key(32, 13),
        ["Notifications__RecipientSalt"] = Key(16, 14),
    };

    public static TheoryData<string, string, string?> BrokenKeys()
    {
        var data = new TheoryData<string, string, string?>();
        void Add(string host, string setting, params string?[] values)
        {
            foreach (var value in values)
            {
                data.Add(host, setting, value);
            }
        }

        Add(Web, "Mfa__SecretKey", null, "canary-not-base64!!", Key(31, 90), Key(33, 91));
        Add(Web, "Applications__SecretPepper", null, "canary-not-base64!!", Key(31, 92));
        Add(Web, "Notifications__PayloadKey", null, "canary-not-base64!!", Key(31, 93), Key(33, 94));
        Add(Web, "Notifications__RecipientSalt", null, "canary-not-base64!!", Key(15, 95));
        Add(Worker, "Notifications__PayloadKey", null, Key(31, 96));
        Add(Worker, "Notifications__RecipientSalt", null, Key(15, 97));
        return data;
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    [MemberData(nameof(BrokenKeys))]
    public async Task A_host_refuses_to_start_and_names_the_setting_but_not_its_value(string host, string setting, string? value)
    {
        var settings = Valid();
        if (value is null)
        {
            settings.Remove(setting);
        }
        else
        {
            settings[setting] = value;
        }

        var (exitCode, output) = await StartAsync(host, settings);

        Assert.True(exitCode is not null and not 0, $"{host} must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains(setting.Replace("__", ":", StringComparison.Ordinal), output, StringComparison.Ordinal);
        if (value is not null)
        {
            Assert.DoesNotContain(value, output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    [InlineData("Applications__RetiredSecretPeppers__1", "canary-not-base64!!")]
    [InlineData("Mfa__RetiredSecretKeys__1", "canary-not-base64!!")]
    [InlineData("Notifications__RetiredPayloadKeys__2", "canary-not-base64!!")]
    public async Task A_broken_retired_key_stops_the_web_host_too(string setting, string value)
    {
        var settings = Valid();
        settings["Applications__SecretPepperId"] = "2";
        settings["Mfa__SecretKeyVersion"] = "2";
        settings[setting] = value;

        var (exitCode, output) = await StartAsync(Web, settings);

        Assert.True(exitCode is not null and not 0, $"the host must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains(setting.Replace("__", ":", StringComparison.Ordinal), output, StringComparison.Ordinal);
        Assert.DoesNotContain(value, output, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-12")]
    [InlineData(Web)]
    [InlineData(Worker)]
    public async Task A_host_refuses_a_key_published_for_the_development_stack_on_a_real_platform_host(string host)
    {
        const string Published = "ZGV2LW9ubHktbm90aWZpY2F0aW9ucy1wYXlsb2FkLWs=";
        var settings = Valid();
        settings["Notifications__PayloadKey"] = Published;
        settings["Security__AllowPublishedDevelopmentKeys"] = "true";
        settings["Platform__Hostname"] = "auth.example.com";

        var (exitCode, output) = await StartAsync(host, settings);

        Assert.True(exitCode is not null and not 0, $"{host} must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains("Notifications:PayloadKey", output, StringComparison.Ordinal);
        Assert.DoesNotContain(Published, output, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-13")]
    [InlineData(Web)]
    [InlineData(Worker)]
    public async Task A_host_outside_development_refuses_a_plain_openbao_token(string host)
    {
        var settings = Valid();
        settings["OpenBao__RoleId"] = "";
        settings["OpenBao__SecretId"] = "";
        settings["OpenBao__Token"] = "canary-operator-token";

        var (exitCode, output) = await StartAsync(host, settings);

        Assert.True(exitCode is not null and not 0, $"{host} must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains("OpenBao:Token", output, StringComparison.Ordinal);
        Assert.DoesNotContain("canary-operator-token", output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-13")]
    public async Task A_development_web_host_without_openbao_needs_the_in_memory_keys_to_be_switched_on()
    {
        var settings = Valid();
        settings["OpenBao__Address"] = "";
        settings["OpenBao__RoleId"] = "";
        settings["OpenBao__SecretId"] = "";

        var (exitCode, output) = await StartAsync(Web, settings, environment: "Development");

        Assert.True(exitCode is not null and not 0, $"the host must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains("Keys:AllowInMemorySigningKeys", output, StringComparison.Ordinal);
    }

    /// <summary>Without its retention connection, or with a period outside 30 to 365 days, the worker would keep client addresses too long or delete them too early without anyone knowing.</summary>
    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [InlineData("Database__RetentionConnectionString", "")]
    [InlineData("Audit__ClientAddresses__RetentionDays", "29")]
    [InlineData("Audit__ClientAddresses__RetentionDays", "366")]
    [InlineData("Audit__ClientAddresses__RetentionDays", "ninety")]
    public async Task A_worker_that_cannot_delete_client_addresses_as_configured_does_not_start(string setting, string value)
    {
        var settings = Valid();
        settings[setting] = value;

        var (exitCode, output) = await StartAsync(Worker, settings);

        Assert.True(exitCode is not null and not 0, $"the worker must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains(setting.Split("__")[^1], output, StringComparison.Ordinal);
    }

    /// <summary>An organization quota of 0, or one nobody could ever reach, would refuse every admin request or protect nothing; the web host does not start with either.</summary>
    [Theory]
    [Trait("FR", "FR-API-004")]
    [Trait("AS", "AS-API-10")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1000001")]
    [InlineData("many")]
    public async Task A_web_host_refuses_an_organization_quota_out_of_bounds(string value)
    {
        var settings = Valid();
        settings["Protocol__AdminRequestsPerOrganizationPerMinute"] = value;

        var (exitCode, output) = await StartAsync(Web, settings);

        Assert.True(exitCode is not null and not 0, $"the web host must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains("AdminRequestsPerOrganizationPerMinute", output, StringComparison.Ordinal);
    }

    /// <summary>A period outside 1 to 3650 days would delete finished outbox rows or ended sessions at once, or never, without anyone knowing.</summary>
    [Theory]
    [Trait("FR", "FR-FND-010")]
    [InlineData("Retention__OutboxDays", "0")]
    [InlineData("Retention__OutboxDays", "3651")]
    [InlineData("Retention__OutboxDays", "thirty")]
    [InlineData("Retention__EndedSessionDays", "0")]
    [InlineData("Retention__EndedSessionDays", "3651")]
    [InlineData("Retention__EndedSessionDays", "thirty")]
    public async Task A_worker_whose_operational_retention_period_is_out_of_bounds_does_not_start(string setting, string value)
    {
        var settings = Valid();
        settings[setting] = value;

        var (exitCode, output) = await StartAsync(Worker, settings);

        Assert.True(exitCode is not null and not 0, $"the worker must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains(setting.Split("__")[^1], output, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [InlineData("Passwords__Argon2__MemoryKiB", "19455")]
    [InlineData("Passwords__Argon2__Iterations", "1")]
    [InlineData("Passwords__Argon2__MaxConcurrent", "0")]
    public async Task A_web_host_refuses_a_password_hashing_cost_out_of_bounds(string setting, string value)
    {
        var settings = Valid();
        settings[setting] = value;
        settings["Valkey__Host"] = "127.0.0.1"; // otherwise the host stops for want of this before it looks at the cost

        var (exitCode, output) = await StartAsync(Web, settings);

        Assert.True(exitCode is not null and not 0, $"the host must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains(setting.Split("__")[^1], output, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-31")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_web_host_whose_breached_password_list_cannot_be_used_does_not_start_and_quotes_nothing_from_it(bool exists)
    {
        var path = Path.Combine(Path.GetTempPath(), "synvro-breached-" + Guid.NewGuid().ToString("N"));
        if (exists)
        {
            await File.WriteAllTextAsync(path, "canary-plain-text-password\n");
        }

        try
        {
            var settings = Valid();
            settings["Passwords__BreachedListPath"] = path;
            settings["Valkey__Host"] = "127.0.0.1";

            var (exitCode, output) = await StartAsync(Web, settings);

            Assert.True(exitCode is not null and not 0, $"the host must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
            Assert.Contains("Passwords:BreachedListPath", output, StringComparison.Ordinal);
            Assert.DoesNotContain("canary-plain", output, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A switch that is neither on nor off, or on without the eraser's connection, must not be guessed at: erasing cannot be undone (FR-RLM-010).</summary>
    [Theory]
    [Trait("FR", "FR-RLM-010")]
    [Trait("AS", "AS-RLM-31")]
    [InlineData("yes", "Organizations:Erasure:Enabled")]
    [InlineData("1", "Organizations:Erasure:Enabled")]
    [InlineData("true", "Database:EraserConnectionString")]
    public async Task A_worker_whose_erasure_settings_cannot_be_used_does_not_start(string enabled, string named)
    {
        var settings = Valid();
        // Everything else the worker insists on, so that only erasure stops it.
        settings["Database__ConnectionString"] = "Host=127.0.0.1;Port=1;Database=x;Username=synvro_app;Password=x";
        settings["Database__RetentionConnectionString"] = "Host=127.0.0.1;Port=1;Database=x;Username=synvro_retention;Password=x";
        settings["Organizations__Erasure__Enabled"] = enabled;

        var (exitCode, output) = await StartAsync(Worker, settings);

        Assert.True(exitCode is not null and not 0, $"the worker must exit with an error, exit code: {(object?)exitCode ?? "still running"}\n{output}");
        Assert.Contains(named, output, StringComparison.Ordinal);
    }

    private static string OutputOf(string host) => Path.GetFullPath(typeof(HostStartupKeyTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == host).Value!);

    /// <summary>Starts a host from its own build output. Exit code null: it was still running after the time limit, so it had not refused to start.</summary>
    private static async Task<(int? ExitCode, string Output)> StartAsync(string host, Dictionary<string, string> keys, string environment = "Production")
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = OutputOf(host),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine(OutputOf(host), host + ".dll"));
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("SYNVRO_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(name);
        }

        start.Environment["DOTNET_ENVIRONMENT"] = environment;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        // Nothing listens there: a host that gets past its keys must not reach any real service.
        start.Environment["SYNVRO_Database__ConnectionString"] = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2";
        start.Environment["SYNVRO_Database__RetentionConnectionString"] = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2";
        start.Environment["SYNVRO_OpenBao__Address"] = "http://127.0.0.1:1";
        start.Environment["SYNVRO_OpenBao__RoleId"] = "none";
        start.Environment["SYNVRO_OpenBao__SecretId"] = "none";
        foreach (var (name, value) in keys)
        {
            start.Environment["SYNVRO_" + name] = value;
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int? exitCode = null;
        try
        {
            await process.WaitForExitAsync(limit.Token);
            exitCode = process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }

        return (exitCode, await stdout + await stderr);
    }
}
