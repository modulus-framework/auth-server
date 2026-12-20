using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;

namespace Synvro.Isolation.Tests;

/// <summary>The outbox dispatcher on a real database (Constitution V): at-least-once publication, idempotent consumers, retry with backoff, dead letter, and safe concurrent workers.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class OutboxDispatcherTests(PostgresFixture pg)
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Consumer(string type, string name, Func<EventMessage, Task>? action = null) : IIntegrationEventConsumer
    {
        public ConcurrentBag<EventMessage> Seen { get; } = [];

        string IIntegrationEventConsumer.Consumer => name;

        public string EventType => type;

        public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
        {
            if (action is not null)
            {
                await action(message);
            }

            Seen.Add(message);
        }
    }

    private OutboxDispatcher Dispatcher(Clock clock, params IIntegrationEventConsumer[] consumers)
    {
        var services = new ServiceCollection();
        foreach (var c in consumers)
        {
            services.AddSingleton(c);
        }

        return new OutboxDispatcher(pg.App, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<OutboxDispatcher>.Instance);
    }

    private async Task<Guid> EnqueueAsync(string type, Guid? organization = null, string step = "keys")
    {
        var id = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id) VALUES (@id, @o, @t, @p::jsonb, 'corr-1')", ("id", id), ("o", (object?)organization ?? DBNull.Value), ("t", type), ("p", $"{{\"actor\":{{\"Type\":\"user\",\"Id\":\"{Guid.Empty}\"}},\"data\":{{\"OrganizationId\":\"{organization}\",\"Step\":\"{step}\"}}}}"));
        return id;
    }

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(string State, int Attempts, string? Error, DateTimeOffset Available)> RowAsync(Guid id)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT state, attempts, last_error, available_at FROM core.outbox_messages WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetString(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetFieldValue<DateTimeOffset>(3));
    }

    private static string NewType() => "test.dispatch." + Guid.NewGuid().ToString("N");

    [Fact]
    [Trait("Rule", "Constitution-V")]
    public async Task A_subscribed_message_is_delivered_once_with_its_content_and_marked_dispatched()
    {
        var type = NewType();
        var org = Guid.CreateVersion7();
        var id = await EnqueueAsync(type, org);
        var consumer = new Consumer(type, "test.one");
        var dispatcher = Dispatcher(new Clock(), consumer);

        Assert.Equal(1, (await dispatcher.RunOnceAsync(10, default)).Dispatched);
        Assert.Equal(0, (await dispatcher.RunOnceAsync(10, default)).Dispatched);

        var seen = Assert.Single(consumer.Seen);
        Assert.Equal((id, org, type, "corr-1"), (seen.Id, seen.OrganizationId, seen.Type, seen.CorrelationId));
        Assert.Equal("user", seen.Actor.Type);
        Assert.Equal("keys", seen.Data.GetProperty("Step").GetString());
        Assert.Equal("Dispatched", (await RowAsync(id)).State);
    }

    [Fact]
    [Trait("Rule", "Constitution-V")]
    public async Task A_message_nobody_subscribes_to_is_left_pending_and_untouched()
    {
        var id = await EnqueueAsync(NewType());
        var dispatcher = Dispatcher(new Clock(), new Consumer(NewType(), "test.other"));

        await dispatcher.RunOnceAsync(10, default);

        var row = await RowAsync(id);
        Assert.Equal(("Pending", 0), (row.State, row.Attempts));
    }

    /// <summary>Audit records and other events without a consumer stayed Pending for ever, so the outbox-lag alert fired for good and a real backlog could not be seen.</summary>
    [Fact]
    [Trait("FR", "FR-OPS-003")]
    [Trait("AS", "AS-OPS-06")]
    public async Task A_message_nobody_subscribes_to_is_closed_after_the_grace_period_and_given_to_no_one()
    {
        var audit = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id) VALUES (@id, @o, 'audit.recorded', '{\"action\":\"user.update\",\"actor\":{\"type\":\"system\"}}', 'corr-1')", ("id", audit), ("o", Guid.CreateVersion7()));
        var other = await EnqueueAsync(NewType());
        var consumer = new Consumer(NewType(), "test.other");
        var clock = new Clock { Now = DateTimeOffset.UtcNow.Add(OutboxDispatcher.UnsubscribedGrace).AddSeconds(30) };

        var dispatcher = Dispatcher(clock, consumer);
        while ((await dispatcher.RunOnceAsync(10, default)).Dropped > 0)
        {
        }

        Assert.Equal("Dispatched", (await RowAsync(audit)).State);
        Assert.Equal("Dispatched", (await RowAsync(other)).State);
        Assert.Empty(consumer.Seen);
    }

    [Fact]
    [Trait("Rule", "Constitution-V")]
    public async Task A_failing_consumer_is_retried_with_backoff_then_dead_lettered_and_only_the_error_type_is_kept()
    {
        var type = NewType();
        var id = await EnqueueAsync(type);
        var clock = new Clock();
        var failing = new Consumer(type, "test.failing", _ => throw new InvalidOperationException("secret-token-in-message"));
        var dispatcher = Dispatcher(clock, failing);

        Assert.Equal(1, (await dispatcher.RunOnceAsync(10, default)).Retried);
        var first = await RowAsync(id);
        Assert.Equal(("Pending", 1, "InvalidOperationException"), (first.State, first.Attempts, first.Error));
        Assert.True(first.Available > clock.Now);
        Assert.DoesNotContain("secret", first.Error, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, (await dispatcher.RunOnceAsync(10, default)).Retried); // not due yet

        for (var attempt = 2; attempt < OutboxDispatcher.MaxAttempts; attempt++)
        {
            clock.Now = clock.Now.AddHours(1);
            Assert.Equal(1, (await dispatcher.RunOnceAsync(10, default)).Retried);
        }

        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(1, (await dispatcher.RunOnceAsync(10, default)).DeadLettered);
        Assert.Equal(("DeadLettered", OutboxDispatcher.MaxAttempts), ((await RowAsync(id)).State, (await RowAsync(id)).Attempts));
    }

    [Fact]
    [Trait("Rule", "Constitution-V")]
    public async Task A_consumer_that_succeeded_is_not_called_again_when_another_consumer_made_the_message_retry()
    {
        var type = NewType();
        var id = await EnqueueAsync(type);
        var clock = new Clock();
        var attempts = 0;
        var good = new Consumer(type, "test.good");
        var flaky = new Consumer(type, "test.flaky", _ => ++attempts == 1 ? throw new TimeoutException() : Task.CompletedTask);
        var dispatcher = Dispatcher(clock, good, flaky);

        Assert.Equal(1, (await dispatcher.RunOnceAsync(10, default)).Retried);
        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(1, (await dispatcher.RunOnceAsync(10, default)).Dispatched);

        Assert.Single(good.Seen); // recorded in consumed_events after its first success
        Assert.Single(flaky.Seen);
        Assert.Equal("Dispatched", (await RowAsync(id)).State);
    }

    [Fact]
    [Trait("Rule", "Constitution-V")]
    public async Task Two_workers_running_at_once_handle_every_message_exactly_once()
    {
        var type = NewType();
        var ids = new List<Guid>();
        for (var i = 0; i < 30; i++)
        {
            ids.Add(await EnqueueAsync(type, Guid.CreateVersion7()));
        }

        var consumer = new Consumer(type, "test.race", _ => Task.Delay(5));
        // The database stamps a message's due time with its own clock, which can run a little ahead of this process (a container VM). A clock held at "now" would never see the newest one due.
        var ahead = new Clock { Now = DateTimeOffset.UtcNow.AddSeconds(30) };
        var one = Dispatcher(ahead, consumer);
        var two = Dispatcher(ahead, consumer);

        async Task Drain(OutboxDispatcher d)
        {
            for (var i = 0; i < 10; i++)
            {
                await d.RunOnceAsync(7, default);
            }
        }

        await Task.WhenAll(Drain(one), Drain(two));

        Assert.Equal(30, consumer.Seen.Count);
        Assert.Equal(30, consumer.Seen.Select(m => m.Id).Distinct().Count());
        foreach (var id in ids)
        {
            Assert.Equal("Dispatched", (await RowAsync(id)).State);
        }
    }
}
