using System.Net;
using System.Net.Http.Json;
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
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Notifications.Api;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Module 003 admin API on the real stack (HTTP, command pipeline, PostgreSQL with RLS): isolation (T015), settings, templates, delivery history, audit.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public class NotificationsAdminApiTests(PostgresFixture pg)
{
    private sealed class AllowAll : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.NewGuid());
    }

    private sealed class Clock2 : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private async Task<IHost> StartAsync()
    {
        var allow = new AllowAll();
        return await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddSynvroCommands();
                s.AddSynvroPersistence(pg.AppConnectionString);
                s.AddSingleton<IPermissionAuthorizer>(allow);
                s.AddSingleton<IStepUpVerifier>(allow);
                s.AddSingleton<ICurrentActor, Admin>();
                s.AddSingleton<IClock, Clock2>();
                s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                s.AddScoped<INotificationAdminStore, PostgresAdminStore>();
                s.AddSingleton<ITemplateValidator, TemplateSandboxValidator>();
                s.AddScoped<NotificationAdminQueries>();
                s.AddScoped<ICommandHandler<PutEmailSettingsCommand, EmailSettingsDto>, PutEmailSettingsHandler>();
                s.AddScoped<ICommandHandler<PutTemplateCommand, TemplateDto>, PutTemplateHandler>();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (context, next) =>
                {
                    var id = Guid.Parse(context.Request.Headers["X-Test-Organization"].First()!);
                    context.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(id), "t", new Uri("https://t.auth.localhost/")));
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapNotificationsApi());
            })).StartAsync();
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, Guid asOrganization, object? body = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Test-Organization", asOrganization.ToString());
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return request;
    }

    private static string Smtp(Guid org, string? passwordRef = null, string security = "starttls") => JsonSerializer.Serialize(new { host = "smtp.example.org", port = 587, security, username = "u", passwordRef = passwordRef ?? $"bao://secret/synvro/organizations/{org}/smtp#password", fromAddress = "no-reply@example.org", enabled = true });

    private async Task<long> CountAsync(string sql, params (string, object)[] parameters)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    [Trait("FR", "FR-NTF-004")]
    public async Task Request_and_response_bodies_match_the_schemas_in_the_openapi_document()
    {
        var contract = new OpenApiBodyValidator(Path.Combine(NotificationsContractTests.RepositoryRoot(), "specs", "003-notifications", "contracts", "openapi.yaml"));
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var org = Guid.CreateVersion7();
        var problems = new List<string>();

        async Task<string> Send(HttpMethod method, string route, string template, object? body, string? ifMatch, int expected)
        {
            var request = Request(method, route.Replace("{org}", org.ToString(), StringComparison.Ordinal), org, body, ifMatch);
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(expected == (int)response.StatusCode, $"{method} {route} answered {(int)response.StatusCode}: {text}");
            if (body is not null)
            {
                problems.AddRange(contract.Request(template, method.Method, JsonSerializer.Serialize(body)).Select(x => $"{method} {template}: {x}"));
            }

            problems.AddRange(contract.Response(template, method.Method, expected, text).Select(x => $"{method} {template}: {x}"));
            return response.Headers.ETag?.Tag ?? string.Empty;
        }

        const string Email = "/admin/v1/organizations/{organizationId}/notifications/email";
        const string TemplatePath = "/admin/v1/organizations/{organizationId}/templates/{key}/{locale}";
        var emailBody = JsonDocument.Parse(Smtp(org)).RootElement;
        await Send(HttpMethod.Put, $"/admin/v1/organizations/{{org}}/notifications/email", Email, emailBody, null, 200);
        await Send(HttpMethod.Get, $"/admin/v1/organizations/{{org}}/notifications/email", Email, null, null, 200);
        var templateRoute = $"/admin/v1/organizations/{{org}}/templates/{TemplateKeys.Reset}/en";
        await Send(HttpMethod.Put, templateRoute, TemplatePath, new { subject = "Reset", bodyHtml = "<p>Hi</p>" }, "\"0\"", 200);
        await Send(HttpMethod.Get, templateRoute, TemplatePath, null, null, 200);
        await Send(HttpMethod.Post, templateRoute + ":preview", TemplatePath + ":preview", new { subject = "Reset", bodyHtml = "<p>Hi</p>" }, null, 200);
        await Send(HttpMethod.Get, "/admin/v1/organizations/{org}/notifications/deliveries", "/admin/v1/organizations/{organizationId}/notifications/deliveries", null, null, 200);

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));

        // A saved template says when it was saved; a built-in one has no such time.
        using var saved = await client.SendAsync(Request(HttpMethod.Get, $"/admin/v1/organizations/{org}/templates/{TemplateKeys.Reset}/en", org));
        Assert.Equal(JsonValueKind.String, JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement.GetProperty("updatedAt").ValueKind);
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-01")]
    public async Task Another_organizations_id_in_any_notification_path_is_404_and_changes_nothing()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();

        var attempts = new[]
        {
            Request(HttpMethod.Get, $"/admin/v1/organizations/{b}/notifications/email", a),
            Request(HttpMethod.Put, $"/admin/v1/organizations/{b}/notifications/email", a, JsonDocument.Parse(Smtp(b)).RootElement),
            Request(HttpMethod.Get, $"/admin/v1/organizations/{b}/notifications/deliveries", a),
            Request(HttpMethod.Get, $"/admin/v1/organizations/{b}/templates/{TemplateKeys.Reset}/en", a),
            Request(HttpMethod.Put, $"/admin/v1/organizations/{b}/templates/{TemplateKeys.Reset}/en", a, new { subject = "s", bodyHtml = "b" }),
            Request(HttpMethod.Post, $"/admin/v1/organizations/{b}/templates/{TemplateKeys.Reset}/en:preview", a, new { subject = "s", bodyHtml = "b" }),
        };
        foreach (var request in attempts)
        {
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        Assert.Equal(0, await CountAsync("SELECT count(*) FROM notify.email_settings WHERE organization_id = @o", ("o", b)));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM notify.templates WHERE organization_id = @o", ("o", b)));
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-01")]
    public async Task Settings_are_created_then_need_the_current_etag_and_are_audited()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var org = Guid.CreateVersion7();
        var url = $"/admin/v1/organizations/{org}/notifications/email";

        using (var missing = await client.SendAsync(Request(HttpMethod.Get, url, org)))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        var body = JsonDocument.Parse(Smtp(org)).RootElement;
        using var created = await client.SendAsync(Request(HttpMethod.Put, url, org, body));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var etag = created.Headers.ETag!.Tag;

        using (var noMatch = await client.SendAsync(Request(HttpMethod.Put, url, org, body)))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, noMatch.StatusCode);
        }

        using (var stale = await client.SendAsync(Request(HttpMethod.Put, url, org, body, "\"99\"")))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }

        using var updated = await client.SendAsync(Request(HttpMethod.Put, url, org, body, etag));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.NotEqual(etag, updated.Headers.ETag!.Tag);

        Assert.Equal(2, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'notification.settings.update'", ("o", org)));
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AB", "AB-16")]
    public async Task Settings_that_would_leak_another_organizations_secret_or_send_credentials_in_clear_are_422()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var org = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var url = $"/admin/v1/organizations/{org}/notifications/email";

        foreach (var json in new[] { Smtp(org, $"bao://secret/synvro/organizations/{other}/smtp#password"), Smtp(org, "bao://secret/synvro/platform/smtp#password"), Smtp(org, security: "none") })
        {
            using var response = await client.SendAsync(Request(HttpMethod.Put, url, org, JsonDocument.Parse(json).RootElement));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        }

        Assert.Equal(0, await CountAsync("SELECT count(*) FROM notify.email_settings WHERE organization_id = @o", ("o", org)));
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    [Trait("AS", "AS-NTF-04")]
    public async Task A_template_with_a_forbidden_variable_is_422_and_a_valid_one_becomes_a_new_version()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var org = Guid.CreateVersion7();
        var url = $"/admin/v1/organizations/{org}/templates/{TemplateKeys.Reset}/en";

        using (var bad = await client.SendAsync(Request(HttpMethod.Put, url, org, new { subject = "Hi", bodyHtml = "{{ secret_key }}" }, "\"0\"")))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        }

        Assert.Equal(0, await CountAsync("SELECT count(*) FROM notify.templates WHERE organization_id = @o", ("o", org)));

        using var first = await client.SendAsync(Request(HttpMethod.Put, url, org, new { subject = "Reset", bodyHtml = "<a href=\"{{ link }}\">go</a>" }, "\"0\""));
        using var second = await client.SendAsync(Request(HttpMethod.Put, url, org, new { subject = "Reset 2", bodyHtml = "<a href=\"{{ link }}\">go</a>" }, first.Headers.ETag!.Tag));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(2, (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetInt32());

        using var read = await client.SendAsync(Request(HttpMethod.Get, url, org));
        Assert.Equal("Reset 2", (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subject").GetString());
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'notification.template.update'", ("o", org)));

        using var system = await client.SendAsync(Request(HttpMethod.Get, $"/admin/v1/organizations/{org}/templates/{TemplateKeys.Verification}/en", org));
        Assert.True((await system.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isSystem").GetBoolean());
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    [Trait("AS", "AS-NTF-11")]
    public async Task A_template_save_names_the_version_read_so_a_later_save_cannot_silently_replace_another()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var org = Guid.CreateVersion7();
        var url = $"/admin/v1/organizations/{org}/templates/{TemplateKeys.Reset}/en";
        object Body(string subject) => new { subject, bodyHtml = "<a href=\"{{ link }}\">go</a>" };
        async Task<(HttpStatusCode Status, string? ETag)> Put(string subject, string? ifMatch)
        {
            using var response = await client.SendAsync(Request(HttpMethod.Put, url, org, Body(subject), ifMatch));
            return (response.StatusCode, response.Headers.ETag?.Tag);
        }

        string readEtag;
        using (var read = await client.SendAsync(Request(HttpMethod.Get, url, org)))
        {
            readEtag = read.Headers.ETag!.Tag;
        }

        Assert.Equal("\"0\"", readEtag);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Put("no header", null)).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Put("ahead", "\"1\"")).Status);
        var first = await Put("first", readEtag);
        Assert.Equal((HttpStatusCode.OK, "\"1\""), (first.Status, first.ETag));
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Put("also from 0", readEtag)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Put("second", first.ETag)).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Put("stale", first.ETag)).Status);
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM notify.template_versions WHERE organization_id = @o", ("o", org)));
    }

    [Fact]
    [Trait("FR", "FR-NTF-004")]
    [Trait("AS", "AS-NTF-06")]
    public async Task Delivery_history_over_http_has_metadata_only_pages_and_is_per_organization()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var org = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await using (var c = await pg.Migrator.OpenConnectionAsync())
        {
            foreach (var (o, i) in new[] { (org, 0), (org, 1), (org, 2), (other, 3) })
            {
                await using var cmd = new NpgsqlCommand("INSERT INTO notify.deliveries (id, organization_id, template_key, locale, recipient_hash, payload_enc, dedupe_key, status, created_at) VALUES (@id, @o, 'password-reset', 'en', @h, @p, @d, 'Queued', now() + @i * interval '1 second')", c);
                cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
                cmd.Parameters.AddWithValue("o", o);
                cmd.Parameters.AddWithValue("h", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
                cmd.Parameters.AddWithValue("p", System.Text.Encoding.UTF8.GetBytes("TOKEN-SECRET"));
                cmd.Parameters.AddWithValue("d", "d" + i);
                cmd.Parameters.AddWithValue("i", i);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        var url = $"/admin/v1/organizations/{org}/notifications/deliveries";
        using var page1 = await client.SendAsync(Request(HttpMethod.Get, url + "?limit=2", org));
        var text = await page1.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(2, json.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain("TOKEN-SECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("payload", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("0102030405 06".Replace(" ", string.Empty), json.GetProperty("items")[0].GetProperty("recipientFingerprint").GetString());

        var cursor = json.GetProperty("nextCursor").GetString()!;
        using var page2 = await client.SendAsync(Request(HttpMethod.Get, url + "?limit=2&cursor=" + Uri.EscapeDataString(cursor), org));
        var second = (await page2.Content.ReadFromJsonAsync<JsonElement>());
        Assert.Equal(1, second.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);

        using var badStatus = await client.SendAsync(Request(HttpMethod.Get, url + "?status=Nope", org));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badStatus.StatusCode);
    }
}
