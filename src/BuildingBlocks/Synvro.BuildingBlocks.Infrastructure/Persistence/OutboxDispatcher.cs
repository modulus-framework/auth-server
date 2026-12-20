using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.BuildingBlocks.Application.Events;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

public sealed record OutboxDispatchSummary(int Dispatched, int Retried, int DeadLettered, int Dropped = 0);

/// <summary>
/// Publishes the transactional outbox (Constitution V): claims due <c>Pending</c> messages that some handler subscribes to, with <c>FOR UPDATE SKIP LOCKED</c> so several
/// instances never take the same message, and gives each to every subscribed handler once (<c>core.consumed_events</c>). A failure schedules a retry with a growing delay and ends in
/// <c>DeadLettered</c> after <see cref="MaxAttempts"/>. A message nobody subscribes to (the audit records, which the database has copied to the audit store at commit, among them) is
/// marked <c>Dispatched</c> once it is <see cref="UnsubscribedGrace"/> old, so that what stays <c>Pending</c> is a real backlog (FR-OPS-003). The delay leaves it to a newer instance that does
/// subscribe, during an upgrade. Runs as <c>synvro_platform</c> (it reads every organization's events); only the error
/// type name is stored, never a message that could hold a secret.
/// <para>Every pending message of an organization whose erasure has started is dropped, subscribed or not (FR-RLM-010): it is marked <c>Dispatched</c> and given to no one. That is done in bulk
/// and apart from delivery, so that its backlog holds up no other organization's messages, and it is what lets the erasure remove the messages.</para>
/// </summary>
public sealed partial class OutboxDispatcher(NpgsqlDataSource dataSource, IServiceScopeFactory scopes, TimeProvider time, ILogger<OutboxDispatcher> logger)
{
    public const int MaxAttempts = 8;

    private const int DropBatch = 1000;

    /// <summary>Shorter than the outbox-lag alert (300 s), far longer than a dispatcher pass.</summary>
    public static readonly TimeSpan UnsubscribedGrace = TimeSpan.FromMinutes(2);

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, Math.Max(0, attempts - 1)), 900));

    public async Task<OutboxDispatchSummary> RunOnceAsync(int batchSize, CancellationToken cancellationToken)
    {
        string[] types;
        await using (var probe = scopes.CreateAsyncScope())
        {
            types = probe.ServiceProvider.GetServices<IIntegrationEventConsumer>().Select(h => h.EventType).Distinct(StringComparer.Ordinal).ToArray();
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", connection, transaction))
        {
            await role.ExecuteNonQueryAsync(cancellationToken);
        }

        var now = time.GetUtcNow();
        var erasing = await ErasingAsync(connection, transaction, cancellationToken);
        var dropped = erasing.Length == 0 ? 0 : await DropAsync(connection, transaction, erasing, now, cancellationToken);
        // A host with no consumer at all says nothing about what others subscribe to.
        dropped += types.Length == 0 ? 0 : await CloseUnsubscribedAsync(connection, transaction, types, now, cancellationToken);
        var due = new List<(Guid Id, Guid? Org, string Type, string Payload, string Correlation, DateTimeOffset Created, int Attempts)>();
        await using (var claim = new NpgsqlCommand(
            "SELECT id, organization_id, type, payload::text, correlation_id, created_at, attempts FROM core.outbox_messages WHERE state = 'Pending' AND available_at <= @now AND type = ANY(@types) AND (organization_id IS NULL OR organization_id <> ALL(@erasing)) ORDER BY created_at, id LIMIT @n FOR UPDATE SKIP LOCKED",
            connection,
            transaction))
        {
            claim.Parameters.AddWithValue("now", now);
            claim.Parameters.AddWithValue("types", types);
            claim.Parameters.AddWithValue("erasing", erasing);
            claim.Parameters.AddWithValue("n", batchSize);
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetInt32(6)));
            }
        }

        int dispatched = 0, retried = 0, dead = 0;
        foreach (var row in due)
        {
            var failure = await DeliverAsync(connection, transaction, row.Id, row.Org, row.Type, row.Payload, row.Correlation, row.Created, cancellationToken);

            if (failure is null)
            {
                await ExecuteAsync(connection, transaction, "UPDATE core.outbox_messages SET state = 'Dispatched', dispatched_at = @now, last_error = NULL WHERE id = @id", cancellationToken, ("now", now), ("id", row.Id));
                dispatched++;
                continue;
            }

            var attempts = row.Attempts + 1;
            var giveUp = attempts >= MaxAttempts;
            await ExecuteAsync(connection, transaction, "UPDATE core.outbox_messages SET attempts = @a, state = @s, available_at = @at, last_error = @e WHERE id = @id", cancellationToken, ("a", attempts), ("s", giveUp ? "DeadLettered" : "Pending"), ("at", now + Backoff(attempts)), ("e", failure), ("id", row.Id));
            LogFailed(logger, row.Id, row.Type, failure, attempts, giveUp);
            if (giveUp)
            {
                dead++;
            }
            else
            {
                retried++;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new OutboxDispatchSummary(dispatched, retried, dead, dropped);
    }

    private static async Task<Guid[]> ErasingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM organizations.organizations WHERE erasure_started_at IS NOT NULL", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return [.. ids];
    }

    private static async Task<int> DropAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] erasing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE core.outbox_messages SET state = 'Dispatched', dispatched_at = @now WHERE id IN (SELECT id FROM core.outbox_messages WHERE state = 'Pending' AND organization_id = ANY(@erasing) LIMIT @n FOR UPDATE SKIP LOCKED)",
            connection,
            transaction);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("erasing", erasing);
        command.Parameters.AddWithValue("n", DropBatch);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> CloseUnsubscribedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string[] types, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE core.outbox_messages SET state = 'Dispatched', dispatched_at = @now WHERE id IN (SELECT id FROM core.outbox_messages WHERE state = 'Pending' AND type <> ALL(@types) AND created_at < @before LIMIT @n FOR UPDATE SKIP LOCKED)",
            connection,
            transaction);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("types", types);
        command.Parameters.AddWithValue("before", now - UnsubscribedGrace);
        command.Parameters.AddWithValue("n", DropBatch);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Gives the message to each subscribed consumer not yet recorded for it. Returns the error type of the first consumer that failed, or null. Database errors of the dispatcher itself are not caught.</summary>
    private async Task<string?> DeliverAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, Guid? organizationId, string type, string payload, string correlation, DateTimeOffset created, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(payload);
        var actor = TryGet(document.RootElement, "actor", out var a) && a.ValueKind == JsonValueKind.Object
            ? new EventActor(TryGet(a, "type", out var t) ? t.GetString() ?? "system" : "system", TryGet(a, "id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetGuid() : null)
            : new EventActor("system", null);
        var message = new EventMessage(id, organizationId, type, actor, TryGet(document.RootElement, "data", out var data) ? data.Clone() : default, correlation, created);

        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetService<IEventScopeInitializer>()?.Initialize(scope.ServiceProvider, message);
        foreach (var handler in scope.ServiceProvider.GetServices<IIntegrationEventConsumer>().Where(h => h.EventType == type))
        {
            await using (var seen = new NpgsqlCommand("SELECT 1 FROM core.consumed_events WHERE consumer = @c AND event_id = @e", connection, transaction))
            {
                seen.Parameters.AddWithValue("c", handler.Consumer);
                seen.Parameters.AddWithValue("e", id);
                if (await seen.ExecuteScalarAsync(cancellationToken) is not null)
                {
                    continue;
                }
            }

            try
            {
                await handler.HandleAsync(message, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ex.GetType().Name;
            }

            await ExecuteAsync(connection, transaction, "INSERT INTO core.consumed_events (consumer, event_id) VALUES (@c, @e) ON CONFLICT DO NOTHING", cancellationToken, ("c", handler.Consumer), ("e", id));
        }

        return null;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string, object)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [LoggerMessage(EventId = 50, Level = LogLevel.Warning, Message = "Outbox message {MessageId} ({EventType}) failed: {ErrorType}, attempt {Attempts}, dead-lettered: {DeadLettered}")]
    private static partial void LogFailed(ILogger logger, Guid messageId, string eventType, string errorType, int attempts, bool deadLettered);
}

/// <summary>The worker loop of the outbox dispatcher: a pass every second, immediately again while a pass was full.</summary>
internal sealed partial class OutboxDispatcherService(OutboxDispatcher dispatcher, ILogger<OutboxDispatcherService> logger) : BackgroundService
{
    private const int Batch = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var full = false;
            try
            {
                var summary = await dispatcher.RunOnceAsync(Batch, stoppingToken);
                full = summary.Dropped > 0 || summary.Dispatched + summary.Retried + summary.DeadLettered >= Batch;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogRunFailed(logger, ex.GetType().Name);
            }

            if (!full)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    [LoggerMessage(EventId = 51, Level = LogLevel.Error, Message = "Outbox dispatcher pass failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}

public static class OutboxDispatcherExtensions
{
    /// <summary>Registers the dispatcher and its worker loop. Needs <c>AddSynvroPersistence</c>; handlers are registered as <see cref="IIntegrationEventConsumer"/> by their modules.</summary>
    public static IServiceCollection AddOutboxDispatcher(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<OutboxDispatcher>();
        services.AddHostedService<OutboxDispatcherService>();
        return services;
    }
}
