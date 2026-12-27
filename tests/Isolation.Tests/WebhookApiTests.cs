using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.ManagementApi.Api;
using Synvro.Modules.ManagementApi.Infrastructure;

#pragma warning disable CA1861 // literal arrays read better in test data
namespace Synvro.Isolation.Tests;

/// <summary>The webhook admin API of module 016 over HTTP, on a real database (FR-API-005).</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
[Trait("FR", "FR-API-005")]
public sealed class WebhookApiTests(PostgresFixture pg) : IAsyncLifetime
{
    private readonly Guid _orgA = Guid.CreateVersion7();
    private readonly Guid _orgB = Guid.CreateVersion7();

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier
    {
        public HashSet<string> Denied { get; } = [];

        public bool SteppedUp { get; set; } = true;

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(!Denied.Contains(permission));

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(SteppedUp);
    }

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-webhook-api";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed class Vault : ISecretVault
    {
        public Dictionary<string, string> Stored { get; } = [];

        public Task PutAsync(string path, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken)
        {
            Stored[path] = values["signing_secret"];
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken)
        {
            Stored.Remove(path);
            return Task.CompletedTask;
        }
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;
    private readonly Allow _allow = new();
    private readonly Vault _vault = new();

    public async Task InitializeAsync() =>
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddLogging();
                    s.AddRouting();
                    s.AddSynvroCommands();
                    s.AddSynvroPersistence(pg.AppConnectionString);
                    s.AddManagementApiModule("secret");
                    s.AddSingleton<ISecretVault>(_vault);
                    s.AddSingleton<IPermissionAuthorizer>(_allow);
                    s.AddSingleton<IStepUpVerifier>(_allow);
                    s.AddSingleton<ICurrentActor, Admin>();
                    s.AddSingleton<ICorrelationContext, Correlation>();
                    s.AddSingleton<IClock, UtcClock>();
                })
                .Configure(app =>
                {
                    app.Use(async (http, next) =>
                    {
                        var (org, slug) = http.Request.Host.Host == "a.auth.localhost" ? (_orgA, "a") : (_orgB, "b");
                        http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), slug, new Uri($"https://{slug}.auth.localhost/")));
                        await next(http);
                    });
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapManagementApi());
                }))
            .StartAsync();

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient Client(string organization = "a") => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    private static string Url(Guid org, string tail = "") => $"/admin/v1/organizations/{org}/webhooks{tail}";

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static object New(string url = "https://hooks.example.com/in", params string[] events) => new { url, events = events.Length == 0 ? ["user.created"] : events };

    private static async Task<string> CodeAsync(HttpResponseMessage response) => (await BodyAsync(response)).GetProperty("code").GetString()!;

    private async Task<(Guid Id, string Secret)> CreateAsync()
    {
        var created = await Client().PostAsync(Url(_orgA), Json(New()));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await BodyAsync(created);
        return (body.GetProperty("id").GetGuid(), body.GetProperty("secret").GetString()!);
    }

    private static HttpRequestMessage Patch(string url, object body, string? ifMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, url) { Content = Json(body) };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return request;
    }

    private async Task<long> CountAsync(string sql, params (string, object)[] ps)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in ps)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task The_signing_secret_is_shown_once_and_only_its_reference_is_stored()
    {
        var (id, secret) = await CreateAsync();

        Assert.True(secret.Length >= 43);
        Assert.Equal(secret, Assert.Single(_vault.Stored).Value);
        Assert.StartsWith($"organizations/{_orgA:D}/webhooks/", Assert.Single(_vault.Stored).Key, StringComparison.Ordinal);
        var read = await Client().GetAsync(Url(_orgA, $"/{id}"));
        Assert.Equal("\"1\"", read.Headers.ETag!.Tag);
        Assert.False((await BodyAsync(read)).TryGetProperty("secret", out _));
        Assert.DoesNotContain(secret, await (await Client().GetAsync(Url(_orgA))).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM api.webhooks WHERE id = @id AND to_jsonb(webhooks)::text LIKE '%' || @s || '%'", ("id", id), ("s", secret)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'webhook.create' AND target_id = @t", ("o", _orgA), ("t", id.ToString())));
    }

    [Fact]
    public async Task A_repeated_create_with_the_same_key_makes_one_webhook_and_keeps_no_secret_for_the_replay()
    {
        HttpRequestMessage Request() => new(HttpMethod.Post, Url(_orgA)) { Content = Json(New()), Headers = { { "Idempotency-Key", "hook-1" } } };
        var first = await BodyAsync(await Client().SendAsync(Request()));

        var second = await BodyAsync(await Client().SendAsync(Request()));

        Assert.Equal(first.GetProperty("id").GetGuid(), second.GetProperty("id").GetGuid());
        Assert.False(second.TryGetProperty("secret", out _));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM api.webhooks WHERE organization_id = @o", ("o", _orgA)));
    }

    [Fact]
    public async Task An_update_needs_the_current_version_and_rotation_a_recent_strong_sign_in()
    {
        var (id, secret) = await CreateAsync();
        var change = new { url = "https://hooks.example.com/other", events = new[] { "user.deleted" }, enabled = false };

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Client().SendAsync(Patch(Url(_orgA, $"/{id}"), change, null))).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Client().SendAsync(Patch(Url(_orgA, $"/{id}"), change, "\"7\""))).StatusCode);
        var updated = await Client().SendAsync(Patch(Url(_orgA, $"/{id}"), change, "\"1\""));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("\"2\"", updated.Headers.ETag!.Tag);
        Assert.False((await BodyAsync(updated)).GetProperty("enabled").GetBoolean());

        _allow.SteppedUp = false;
        Assert.Equal("auth.step_up_required", await CodeAsync(await Client().PostAsync(Url(_orgA, $"/{id}:rotate-secret"), null)));
        _allow.SteppedUp = true;
        var rotated = await BodyAsync(await Client().PostAsync(Url(_orgA, $"/{id}:rotate-secret"), null));
        Assert.NotEqual(secret, rotated.GetProperty("secret").GetString());
        Assert.Equal(rotated.GetProperty("secret").GetString(), Assert.Single(_vault.Stored).Value);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'webhook.rotate_secret'", ("o", _orgA)));
    }

    [Fact]
    public async Task Removing_a_webhook_removes_its_secret()
    {
        var (id, _) = await CreateAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await Client().DeleteAsync(Url(_orgA, $"/{id}"))).StatusCode);

        Assert.Empty(_vault.Stored);
        Assert.Equal(HttpStatusCode.NotFound, (await Client().GetAsync(Url(_orgA, $"/{id}"))).StatusCode);
    }

    [Fact]
    public async Task Another_organization_reaches_nothing_and_a_private_address_or_unknown_event_is_refused()
    {
        var (id, _) = await CreateAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").GetAsync(Url(_orgA, $"/{id}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").GetAsync(Url(_orgB, $"/{id}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").DeleteAsync(Url(_orgB, $"/{id}"))).StatusCode);
        Assert.Empty((await BodyAsync(await Client("b").GetAsync(Url(_orgB)))).GetProperty("items").EnumerateArray());
        foreach (var address in new[] { "https://10.0.0.5/in", "https://169.254.169.254/latest", "https://[::1]/in" })
        {
            Assert.Equal("webhook.url_not_allowed", await CodeAsync(await Client().PostAsync(Url(_orgA), Json(New(address)))));
        }

        Assert.Equal("webhook.event_unknown", await CodeAsync(await Client().PostAsync(Url(_orgA), Json(New(events: "user.*")))));
        Assert.Single(_vault.Stored);
    }

    [Fact]
    public async Task Without_the_permission_nothing_is_read_or_changed()
    {
        var (id, _) = await CreateAsync();
        _allow.Denied.Add("webhook.read");
        _allow.Denied.Add("webhook.manage");

        Assert.Equal(HttpStatusCode.Forbidden, (await Client().GetAsync(Url(_orgA))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client().GetAsync(Url(_orgA, $"/{id}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client().PostAsync(Url(_orgA), Json(New()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client().DeleteAsync(Url(_orgA, $"/{id}"))).StatusCode);
    }

    [Fact]
    public async Task A_test_event_is_queued_listed_and_can_be_replayed_and_a_disabled_webhook_refuses_it()
    {
        var (id, _) = await CreateAsync();

        var test = await BodyAsync(await Client().PostAsync(Url(_orgA, $"/{id}:test"), null));
        Assert.Equal("Queued", test.GetProperty("status").GetString());
        var delivery = test.GetProperty("id").GetGuid();
        var listed = Assert.Single((await BodyAsync(await Client().GetAsync(Url(_orgA, $"/{id}/deliveries")))).GetProperty("items").EnumerateArray().ToList());
        Assert.Equal(delivery, listed.GetProperty("id").GetGuid());

        await ExecuteAsync("UPDATE api.webhook_deliveries SET status = 'DeadLettered', attempts = 8 WHERE id = @id", ("id", delivery));
        var replayed = await BodyAsync(await Client().PostAsync(Url(_orgA, $"/{id}/deliveries/{delivery}:replay"), null));
        Assert.Equal("Queued", replayed.GetProperty("status").GetString());
        Assert.Equal(0, replayed.GetProperty("attempts").GetInt32());
        await ExecuteAsync("UPDATE api.webhook_deliveries SET payload = NULL WHERE id = @id", ("id", delivery));
        Assert.Equal("webhook.delivery_expired", await CodeAsync(await Client().PostAsync(Url(_orgA, $"/{id}/deliveries/{delivery}:replay"), null)));

        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").GetAsync(Url(_orgB, $"/{id}/deliveries"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").PostAsync(Url(_orgB, $"/{id}/deliveries/{delivery}:replay"), null)).StatusCode);
        await Client().SendAsync(Patch(Url(_orgA, $"/{id}"), new { url = "https://hooks.example.com/in", events = new[] { "user.created" }, enabled = false }, "\"1\""));
        Assert.Equal("webhook.disabled", await CodeAsync(await Client().PostAsync(Url(_orgA, $"/{id}:test"), null)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'webhook.test'", ("o", _orgA)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'webhook.replay'", ("o", _orgA)));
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

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("AS", "AS-API-03")]
    public async Task The_list_pages_without_repeats_and_refuses_a_page_size_out_of_range_or_a_bad_cursor()
    {
        var made = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            made.Add((await CreateAsync()).Id);
        }

        var first = await BodyAsync(await Client().GetAsync(Url(_orgA, "?limit=2")));
        var second = await BodyAsync(await Client().GetAsync(Url(_orgA, $"?limit=2&cursor={first.GetProperty("nextCursor").GetString()}")));

        var seen = first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray()).Select(i => i.GetProperty("id").GetGuid()).ToList();
        Assert.Equal(made.Order(), seen.Order());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);
        foreach (var query in new[] { "?limit=0", "?limit=201", "?cursor=nonsense" })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Client().GetAsync(Url(_orgA, query))).StatusCode);
        }
    }
}
