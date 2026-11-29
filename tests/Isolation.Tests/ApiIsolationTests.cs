using System.Net;
using System.Net.Http.Json;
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
using Synvro.Modules.OrganizationTenancy.Api;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// T023: every organization-scoped endpoint of module 001 on the real stack (HTTP, command pipeline, PostgreSQL with RLS and PlatformScope). Organization A's administrator
/// uses organization B's id in every path: the answer is 404 and nothing of B is read or changed (AS-RLM-14).
/// </summary>
[Collection("postgres")]
public class ApiIsolationTests(PostgresFixture pg)
{
    private sealed class AllowAll : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class TenantAdmin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.NewGuid());
    }

    private sealed class SystemClock2 : IClock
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
                s.AddOrganizationTenancy();
                s.AddSingleton<IPermissionAuthorizer>(allow);
                s.AddSingleton<IStepUpVerifier>(allow);
                s.AddSingleton<ICurrentActor, TenantAdmin>();
                s.AddSingleton<IClock, SystemClock2>();
                s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                // Stands in for organization resolution: the organization of the request comes from the "host", here a header.
                app.Use(async (context, next) =>
                {
                    var id = Guid.Parse(context.Request.Headers["X-Test-Organization"].First()!);
                    context.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(id), "t", new Uri("https://t.auth.localhost/")));
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapOrganizationTenancyApi());
            })).StartAsync();
    }

    private async Task<Guid> CreateActiveAsync(IHost host, string slug)
    {
        // Created by a platform command (no organization context), so it goes through a scope of its own.
        await using var scope = host.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand(slug, slug, $"{slug}.auth.localhost", null, "owner@example.test"));
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("UPDATE organizations.organizations SET status = 'Active' WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", created.Value.Id);
        await cmd.ExecuteNonQueryAsync();
        return created.Value.Id;
    }

    private async Task<string> ScalarAsync(string sql, Guid id)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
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

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-14")]
    public async Task Another_organizations_id_in_any_organization_scoped_path_is_404_and_reveals_or_changes_nothing()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var a = await CreateActiveAsync(host, "iso-a-" + Guid.NewGuid().ToString("N")[..6]);
        var b = await CreateActiveAsync(host, "iso-b-" + Guid.NewGuid().ToString("N")[..6]);
        var nameBefore = await ScalarAsync("SELECT name FROM organizations.organizations WHERE id = @id", b);

        var attempts = new[]
        {
            Request(HttpMethod.Get, $"/admin/v1/organizations/{b}/settings", a),
            Request(HttpMethod.Put, $"/admin/v1/organizations/{b}/settings", a, SettingsDocument.Default(), "\"1\""),
            Request(HttpMethod.Patch, $"/admin/v1/organizations/{b}", a, new OrganizationPatch("Hijacked"), "\"1\""),
            Request(HttpMethod.Get, $"/admin/v1/organizations/{b}", a),
            Request(HttpMethod.Post, $"/admin/v1/organizations/{b}/config:export", a),
        };
        foreach (var request in attempts)
        {
            var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("iso-b-", body, StringComparison.Ordinal);
        }

        Assert.Equal(nameBefore, await ScalarAsync("SELECT name FROM organizations.organizations WHERE id = @id", b));
        Assert.Equal("1", await ScalarAsync("SELECT row_version FROM organizations.organizations WHERE id = @id", b));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @id AND type = 'organization.settings_changed'", b));

        // The same calls for the own id work on the same stack.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, $"/admin/v1/organizations/{a}/settings", a))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, $"/admin/v1/organizations/{a}", a))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-14")]
    public async Task A_tenant_administrator_cannot_list_organizations_or_read_one_by_guessing_its_id()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var a = await CreateActiveAsync(host, "iso-c-" + Guid.NewGuid().ToString("N")[..6]);

        var list = await client.SendAsync(Request(HttpMethod.Get, "/admin/v1/organizations", a));
        var guess = await client.SendAsync(Request(HttpMethod.Get, $"/admin/v1/organizations/{Guid.NewGuid()}", a));

        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode); // the default platform check denies everyone until module 002
        Assert.Equal(HttpStatusCode.NotFound, guess.StatusCode);
    }

    private static readonly string[] Canaries =
    [
        "Pa55w0rd!",
        "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJjYW5hcnkifQ.c2lnbmF0dXJl",
        "-----BEGIN PRIVATE KEY-----",
        "recovery-code-7Q4X-9ZK2",
        "s3cr3t-client-secret-canary",
    ];

    // T024 / Constitution IV: secrets sent through the module's endpoints are refused and never echoed, queued as events or audited.
    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-18")]
    public async Task A_request_body_with_a_setting_nothing_enforces_is_422_and_stores_nothing()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var a = await CreateActiveAsync(host, "iso-s-" + Guid.NewGuid().ToString("N")[..6]);
        var url = $"/admin/v1/organizations/{a}/settings";
        var body = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(SettingsDocument.Write(SettingsDocument.Default()))!;
        body["issuer"] = "https://login.example.com/";
        body["recovery"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = false };

        var refused = await client.SendAsync(Request(HttpMethod.Put, url, a, body, "\"1\""));
        var problem = await refused.Content.ReadAsStringAsync();
        body.Remove("issuer");
        body["recovery"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = true };
        var accepted = await client.SendAsync(Request(HttpMethod.Put, url, a, body, "\"1\""));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("recovery.enabled", problem, StringComparison.Ordinal);
        Assert.Contains("\"issuer\"", problem, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode); // the refusal stored nothing: the first version still matches
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-RLM-006")]
    public async Task Canary_secrets_sent_through_settings_and_import_never_reach_responses_events_or_audit()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var a = await CreateActiveAsync(host, "iso-d-" + Guid.NewGuid().ToString("N")[..6]);
        var responses = new List<string>();

        foreach (var canary in Canaries)
        {
            var settings = SettingsDocument.Default() with { Email = new System.Text.Json.Nodes.JsonObject { ["smtpPassword"] = canary, ["from"] = "no-reply@example.com" } };
            var put = await client.SendAsync(Request(HttpMethod.Put, $"/admin/v1/organizations/{a}/settings", a, settings, "\"1\""));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, put.StatusCode);
            responses.Add(await put.Content.ReadAsStringAsync());

            var document = new
            {
                schemaVersion = 1,
                organization = new { name = "Imp", slug = "imp-" + Guid.NewGuid().ToString("N")[..6], primaryHostname = "imp-" + Guid.NewGuid().ToString("N")[..6] + ".auth.localhost" },
                settings = SettingsDocument.Default(),
                applications = new[] { new { name = "app", clientSecret = canary } },
                scopes = Array.Empty<object>(),
                roles = Array.Empty<object>(),
                identityProviders = Array.Empty<object>(),
            };
            var import = await client.SendAsync(Request(HttpMethod.Post, "/admin/v1/organizations:import", a, new { document, dryRun = false }));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, import.StatusCode);
            responses.Add(await import.Content.ReadAsStringAsync());
        }

        await using var c = await pg.Migrator.OpenConnectionAsync();
        foreach (var canary in Canaries)
        {
            Assert.DoesNotContain(responses, r => r.Contains(canary, StringComparison.Ordinal));
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM core.outbox_messages WHERE payload::text LIKE '%' || @c || '%'", c);
            cmd.Parameters.AddWithValue("c", canary);
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
            await using var settingsCmd = new NpgsqlCommand("SELECT count(*) FROM organizations.organizations WHERE settings_jsonb::text LIKE '%' || @c || '%'", c);
            settingsCmd.Parameters.AddWithValue("c", canary);
            Assert.Equal(0L, (long)(await settingsCmd.ExecuteScalarAsync())!);
        }
    }
}
