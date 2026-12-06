using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The operator's command of the Worker image (FR-OPS-004): <c>requeue-dead-letter &lt;message-id&gt; --operator &lt;user-id&gt;</c>. It puts one given-up event back and records that in the audit chain. Exit code 0: done.
/// 1: refused or failed, with the reason. 2: arguments or settings are missing.
/// </summary>
public static class RequeueDeadLetterCli
{
    public const string Name = "requeue-dead-letter";

    public const string DiscardName = "discard-dead-letter";

    private const string DatabaseSetting = "Database:ConnectionString";

    private const string Usage = $"Usage: {Name} or {DiscardName} <message-id>\nSetting (environment, prefix SYNVRO_): {DatabaseSetting}. Find the id in the web log (event 50) or in core.outbox_messages; fix the cause first.";

    /// <param name="arguments">What follows the command's name.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, IConfiguration configuration, TextWriter output, TextWriter error, CancellationToken cancellationToken, bool discard = false)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (arguments.Count != 3 || arguments[1] != "--operator" || !Guid.TryParse(arguments[0], out var id) || !Guid.TryParse(arguments[2], out var operatorId))
        {
            await error.WriteLineAsync(Usage);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(configuration[DatabaseSetting]))
        {
            await error.WriteLineAsync($"Missing settings: {DatabaseSetting}.");
            await error.WriteLineAsync(Usage);
            return 2;
        }

        try
        {
            await using var database = NpgsqlDataSource.Create(configuration[DatabaseSetting]!);
            switch (discard
                ? await OutboxRequeue.DiscardAsync(database, id, operatorId, DateTimeOffset.UtcNow, cancellationToken)
                : await OutboxRequeue.RunAsync(database, id, operatorId, DateTimeOffset.UtcNow, cancellationToken))
            {
                case RequeueOutcome.Requeued:
                    await output.WriteLineAsync(discard
                        ? $"Event {id:D} is discarded for good and its content erased. The act is recorded in the audit trail."
                        : $"Event {id:D} is pending again with its attempts cleared. The act is recorded in the audit trail.");
                    return 0;
                case RequeueOutcome.UnknownOperator:
                    await error.WriteLineAsync("Stopped: the operator is not an active platform administrator; nothing was changed.");
                    return 1;
                case RequeueOutcome.NotDeadLettered:
                    await error.WriteLineAsync($"Stopped: event {id:D} is not dead-lettered; nothing was changed.");
                    return 1;
                default:
                    await error.WriteLineAsync($"Stopped: no event {id:D}.");
                    return 1;
            }
        }
        catch (PostgresException ex)
        {
            await error.WriteLineAsync($"Stopped: the database refused ({ex.SqlState}): {ex.MessageText}");
        }
        catch (Exception ex) when (ex is NpgsqlException or ArgumentException)
        {
            // Only the type: a connection string that cannot be parsed would be quoted in the message.
            await error.WriteLineAsync($"Stopped: the database could not be used ({ex.GetType().Name}). Check '{DatabaseSetting}'.");
        }

        return 1;
    }
}
