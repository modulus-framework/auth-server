using Microsoft.Extensions.Configuration;
using Npgsql;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>
/// The operator's command of the Worker image (FR-RLM-010): <c>erase-secrets &lt;organization-id&gt;</c>. It signs in to OpenBao with the token the operator gives it for this run, in a
/// setting of its own, and never with what the Worker is configured with. The token is taken from configuration (the environment), never from an argument, which other users of the
/// machine could read. Exit code 0: done. 1: refused or failed, with the reason. 2: arguments or settings are missing.
/// </summary>
public static class EraseSecretsCli
{
    public const string Name = "erase-secrets";

    public const string OperatorTokenSetting = "Organizations:Erasure:OperatorToken";

    private const string EraserSetting = "Database:EraserConnectionString";

    private const string AlreadyDestroyed = "--keys-already-destroyed";

    private const string Usage =
        $"""
        Usage: {Name} <organization-id> [{AlreadyDestroyed}]
        Settings (environment, prefix SYNVRO_): {OperatorTokenSetting} (your own OpenBao token), {EraserSetting}, OpenBao:Address.
        {AlreadyDestroyed}: confirm that an OpenBao holding none of the recorded keys is the right one, for example after restoring the database.
        """;

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    /// <param name="arguments">What follows the command's name.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, IConfiguration configuration, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (arguments.Count is < 1 or > 2 || !Guid.TryParse(arguments[0], out var organization) || (arguments.Count == 2 && arguments[1] != AlreadyDestroyed))
        {
            await error.WriteLineAsync(Usage);
            return 2;
        }

        var token = configuration[OperatorTokenSetting];
        var eraser = configuration[EraserSetting];
        var address = configuration[OpenBaoOptions.Section + ":Address"];
        var missing = new (string Setting, string? Value)[] { (OperatorTokenSetting, token), (EraserSetting, eraser), ("OpenBao:Address", address) }
            .Where(s => string.IsNullOrWhiteSpace(s.Value)).Select(s => s.Setting).ToList();
        if (missing.Count > 0 || !Uri.TryCreate(address!.TrimEnd('/') + "/", UriKind.Absolute, out var baseAddress))
        {
            await error.WriteLineAsync(missing.Count > 0 ? $"Missing settings: {string.Join(", ", missing)}." : "Setting 'OpenBao:Address' is not an address.");
            await error.WriteLineAsync(Usage);
            return 2;
        }

        var options = new OpenBaoErasureOptions(
            token!.Trim(), configuration[OpenBaoOptions.Section + ":TransitMount"] ?? "transit", configuration[OpenBaoOptions.Section + ":KvMount"] ?? "secret");
        try
        {
            await using var database = NpgsqlDataSource.Create(eraser!);
            using var http = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(30) };
            var result = await new OpenBaoErasure(database, http, options, new Clock()).RunAsync(organization, arguments.Count == 2, cancellationToken);
            await output.WriteLineAsync($"Destroyed for organization {organization:D}: {result.Secrets} secrets and {result.Keys} keys, each seen to be gone. Both steps are recorded.");
            return 0;
        }
        catch (ErasureRefusedException ex)
        {
            await error.WriteLineAsync("Stopped: " + ex.Message);
        }
        catch (PostgresException ex)
        {
            await error.WriteLineAsync($"Stopped: the database refused ({ex.SqlState}): {ex.MessageText}");
        }
        catch (Exception ex) when (ex is NpgsqlException or ArgumentException)
        {
            // Only the type: a connection string that cannot be parsed would be quoted in the message.
            await error.WriteLineAsync($"Stopped: the database could not be used ({ex.GetType().Name}). Check '{EraserSetting}'.");
        }

        return 1;
    }
}
