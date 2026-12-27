using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.ManagementApi.Application;
using Synvro.Modules.ManagementApi.Domain;
using Synvro.Modules.ManagementApi.Infrastructure;

#pragma warning disable CA1861 // literal arrays read better in test data
namespace Synvro.Isolation.Tests;

/// <summary>Webhook delivery on a real database (FR-API-005, AS-API-06, AS-API-07).</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
[Trait("FR", "FR-API-005")]
[Trait("AS", "AS-API-07")]
public sealed class WebhookDeliveryTests(PostgresFixture pg)
{
    private const string Secret = "the-endpoint-secret";

    private sealed class Sender : IWebhookSender
    {
        public List<(string Url, byte[] Body, long Timestamp, string Signature)> Sent { get; } = [];

        public string? Failure { get; set; }

        public Task<WebhookSendResult> SendAsync(string url, byte[] body, long timestamp, string signature, CancellationToken cancellationToken)
        {
            Sent.Add((url, body, timestamp, signature));
            return Task.FromResult(Failure is null ? new WebhookSendResult(200, null) : new WebhookSendResult(500, Failure));
        }
    }

    private sealed class Secrets : IWebhookSecretReader
    {
        public Task<string> ReadAsync(string reference, CancellationToken cancellationToken) => Task.FromResult(Secret);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow.AddMinutes(1); // after what the test queues

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Sender _sender = new();
    private readonly Clock _clock = new();

    private WebhookDeliveryProcessor Processor() => new(new PostgresWebhookSendStore(pg.App), _sender, new Secrets(), _clock, NullLogger<WebhookDeliveryProcessor>.Instance);

    private async Task<Guid> WebhookAsync(Guid organization, bool enabled = true, params string[] events)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync("INSERT INTO api.webhooks (id, organization_id, url, subscribed_events, secret_ref, enabled) VALUES (@id, @o, 'https://hooks.example.com/in', @e, 'ref', @on)",
            ("id", id), ("o", organization), ("e", events.Length == 0 ? new[] { "user.created" } : events), ("on", enabled));
        return id;
    }

    private async Task ExecuteAsync(string sql, params (string, object)[] ps)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in ps)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private async Task<T?> ScalarAsync<T>(string sql, params (string, object)[] ps)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in ps)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync() is T value2 ? value2 : default;
    }

    private Task<string?> StatusAsync(Guid webhook) => ScalarAsync<string>("SELECT status FROM api.webhook_deliveries WHERE webhook_id = @w", ("w", webhook));

    private static EventMessage Event(Guid? organization, string type, object data) =>
        new(Guid.CreateVersion7(), organization, type, new EventActor("user", Guid.CreateVersion7()), JsonSerializer.SerializeToElement(data), "corr-1", DateTimeOffset.UtcNow); // as the outbox writes it

    private Task FanOutAsync(EventMessage message) => new WebhookFanOut(message.Type, new PostgresWebhookSendStore(pg.App)).HandleAsync(message, default);

    [Fact]
    public async Task An_event_is_queued_once_for_each_enabled_subscriber_of_its_organization_only_without_free_text()
    {
        var (org, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var subscribed = await WebhookAsync(org, true, "organization.status_changed", "user.created");
        var disabled = await WebhookAsync(org, false, "organization.status_changed");
        var unsubscribed = await WebhookAsync(org);
        var foreign = await WebhookAsync(other, true, "organization.status_changed");
        var message = Event(org, "organization.status_changed", new { OrganizationId = org, From = "Active", To = "Suspended", Reason = "Ada asked" });

        await FanOutAsync(message);
        await FanOutAsync(message);

        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM api.webhook_deliveries WHERE webhook_id = @w", ("w", subscribed)));
        foreach (var none in new[] { disabled, unsubscribed, foreign })
        {
            Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM api.webhook_deliveries WHERE webhook_id = @w", ("w", none)));
        }

        var payload = await ScalarAsync<string>("SELECT payload::text FROM api.webhook_deliveries WHERE webhook_id = @w", ("w", subscribed));
        var body = JsonDocument.Parse(payload!).RootElement;
        Assert.Equal(message.Id, body.GetProperty("id").GetGuid());
        Assert.Equal("organization.status_changed", body.GetProperty("type").GetString());
        Assert.Equal(org, body.GetProperty("organizationId").GetGuid());
        Assert.Equal("Suspended", body.GetProperty("data").GetProperty("to").GetString());
        Assert.DoesNotContain("Ada asked", payload!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AS", "AS-API-06")]
    public async Task A_due_delivery_is_sent_signed_and_marked_delivered()
    {
        var org = Guid.CreateVersion7();
        var webhook = await WebhookAsync(org);
        await FanOutAsync(Event(org, "user.created", new { UserId = Guid.CreateVersion7() }));

        await Processor().RunOrganizationAsync(org, default);
        await Processor().RunOrganizationAsync(org, default);

        var sent = Assert.Single(_sender.Sent);
        Assert.True(WebhookSignature.Verify(Encoding.UTF8.GetBytes(Secret), sent.Timestamp, sent.Body, sent.Signature, _clock.Now));
        Assert.Equal("Delivered", await StatusAsync(webhook));
    }

    [Fact]
    public async Task A_failing_receiver_is_retried_with_growing_delays_then_dead_lettered_with_an_event()
    {
        var org = Guid.CreateVersion7();
        var webhook = await WebhookAsync(org);
        await FanOutAsync(Event(org, "user.created", new { UserId = Guid.CreateVersion7() }));
        _sender.Failure = "http_500";
        var delays = new List<TimeSpan>();

        for (var attempt = 1; attempt <= 8; attempt++)
        {
            await Processor().RunOrganizationAsync(org, default);
            if (attempt < 8)
            {
                Assert.Equal("Failed", await StatusAsync(webhook));
                var next = await ScalarAsync<DateTime>("SELECT next_attempt_at FROM api.webhook_deliveries WHERE webhook_id = @w", ("w", webhook));
                delays.Add(next - _clock.Now.UtcDateTime);
                await Processor().RunOrganizationAsync(org, default); // not due yet
                _clock.Now = new DateTimeOffset(next, TimeSpan.Zero).AddSeconds(1);
            }
        }

        Assert.Equal(8, _sender.Sent.Count);
        Assert.Equal(delays.Order(), delays);
        Assert.True(delays[^1] > delays[0]);
        Assert.Equal("DeadLettered", await StatusAsync(webhook));
        Assert.Equal("http_500", await ScalarAsync<string>("SELECT last_error FROM api.webhook_deliveries WHERE webhook_id = @w", ("w", webhook)));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'webhook.delivery_failed'", ("o", org)));
    }

    [Fact]
    public async Task A_disabled_webhook_is_not_sent_to_and_old_payloads_are_cleared()
    {
        var org = Guid.CreateVersion7();
        var webhook = await WebhookAsync(org);
        await FanOutAsync(Event(org, "user.created", new { UserId = Guid.CreateVersion7() }));
        await ExecuteAsync("UPDATE api.webhooks SET enabled = false WHERE id = @w", ("w", webhook));

        await Processor().RunOrganizationAsync(org, default);
        Assert.Empty(_sender.Sent);

        _clock.Now = _clock.Now.AddDays(31);
        await Processor().RunOrganizationAsync(org, default);
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM api.webhook_deliveries WHERE webhook_id = @w AND payload IS NULL AND status = 'DeadLettered'", ("w", webhook)));
    }

    [Fact]
    [Trait("AS", "AS-API-06")]
    public async Task The_sender_posts_the_signature_headers_and_refuses_a_private_address()
    {
        var headers = new Dictionary<string, string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var receiver = builder.Build();
        receiver.Urls.Add("http://127.0.0.1:0");
        receiver.MapPost("/in", (HttpRequest request) =>
        {
            foreach (var header in request.Headers)
            {
                headers[header.Key] = header.Value.ToString();
            }

            return Results.Ok();
        });
        await receiver.StartAsync();
        var url = receiver.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/in";

        using (var open = new HttpWebhookSender(allowPrivateNetworks: true))
        {
            var sent = await open.SendAsync(url, "{}"u8.ToArray(), 1_800_000_000, "abc", default);
            Assert.Null(sent.Error);
        }

        Assert.Equal("1800000000", headers["Synvro-Webhook-Timestamp"]);
        Assert.Equal("abc", headers["Synvro-Webhook-Signature"]);
        Assert.StartsWith("application/json", headers["Content-Type"], StringComparison.Ordinal);
        using var guarded = new HttpWebhookSender(allowPrivateNetworks: false);
        Assert.Equal("address_blocked", (await guarded.SendAsync(url, "{}"u8.ToArray(), 1_800_000_000, "abc", default)).Error);
    }
}
