using System.Net.Http.Headers;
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
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Api;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Authorization.Api;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The admin API through the real bearer path: an integration client gets a real OpenIddict access token (client credentials, scope <c>admin</c>), the admin bearer middleware turns it into
/// a caller, RBAC (module 013) resolves the roles of the <b>client subject</b>, and the real application and authorization endpoints answer (FR-API-002, AS-API-02).
/// The only test-local piece is the few lines that copy the caller into <c>ICurrentActor</c>, which <c>Synvro.Host.Web</c> does in <c>UseBearerActor</c> (internal to that project).
/// </summary>
[Collection("postgres")]
public sealed class AdminApiEndToEndTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();

    private sealed class RequestActor : ICurrentActor
    {
        public EventActor Actor { get; set; } = new("anonymous", null);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-admin-e2e";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await ExecAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'user', @u, 'organization-owner', @u)", ("id", Guid.CreateVersion7()), ("org", OrgA), ("u", Owner));
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddLogging();
                    s.AddRouting();
                    s.AddSynvroCommands();
                    s.AddSynvroPersistence(pg.AppConnectionString);
                    s.AddAuthorizationModule();
                    s.AddApplicationsModule(new ClientSecretPepperOptions(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 9)).ToArray())));
                    s.AddProtocolModule(new ProtocolOptions(RequireHttps: false));
                    s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                    s.AddScoped<RequestActor>();
                    s.AddScoped<ICurrentActor>(sp => sp.GetRequiredService<RequestActor>());
                    s.AddSingleton<ICorrelationContext, Correlation>();
                    s.AddSingleton<IClock, UtcClock>();
                    s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                })
                .Configure(app =>
                {
                    app.Use(async (http, next) =>
                    {
                        var (org, slug) = http.Request.Host.Host switch
                        {
                            "a.auth.localhost" => (OrgA, "a"),
                            "b.auth.localhost" => (OrgB, "b"),
                            _ => (Guid.Empty, string.Empty),
                        };
                        if (org == Guid.Empty)
                        {
                            http.Response.StatusCode = 421;
                            return;
                        }

                        http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), slug, new Uri($"https://{slug}.auth.localhost/")));
                        await next(http);
                    });
                    app.UseRouting();
                    app.UseProtocol();
                    app.Use(async (http, next) =>
                    {
                        if (http.RequestServices.GetRequiredService<IAdminCallerAccessor>().Current is { } caller)
                        {
                            http.RequestServices.GetRequiredService<RequestActor>().Actor = new EventActor(caller.IsClient ? "client" : "user", caller.UserId);
                        }

                        await next(http);
                    });
                    app.UseEndpoints(e =>
                    {
                        e.MapApplicationsApi();
                        e.MapAuthorizationApi();
                    });
                }))
            .StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        await cmd.ExecuteNonQueryAsync();
    }

    private HttpClient Client(string organization) => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    /// <summary>Registers an integration application with the <c>admin</c> scope as the organization owner (real commands, real RBAC).</summary>
    private async Task<(Guid Id, string ClientId, string Secret)> CreateBotAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")));
        scope.ServiceProvider.GetRequiredService<RequestActor>().Actor = new EventActor("user", Owner);
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateApplicationCommand("Integration bot", "m2m", null, ["admin"], null, null, null));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return (created.Value.Application.Id, created.Value.Application.ClientId, created.Value.ClientSecret!);
    }

    private async Task<string> TokenAsync(string organization, string clientId, string secret)
    {
        var response = await Client(organization).PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret, ["scope"] = "admin" }));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("access_token").GetString()!;
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null) { request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); }
        if (body is not null) { request.Content = JsonContent.Create(body); }
        return request;
    }

    [Fact]
    [Trait("FR", "FR-API-002")]
    [Trait("AS", "AS-API-02")]
    public async Task An_integration_client_uses_the_admin_api_with_exactly_the_roles_of_its_client_subject()
    {
        var bot = await CreateBotAsync();
        var token = await TokenAsync("a", bot.ClientId, bot.Secret);
        var apps = $"/admin/v1/organizations/{OrgA}/applications";

        // A valid token alone grants nothing: the client holds no role yet (deny by default).
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").SendAsync(Request(HttpMethod.Get, apps, token))).StatusCode);

        // No token, a garbage token, and the same token on another organization's host are all 401.
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client("a").SendAsync(Request(HttpMethod.Get, apps, null))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client("a").SendAsync(Request(HttpMethod.Get, apps, "not-a-token"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client("b").SendAsync(Request(HttpMethod.Get, $"/admin/v1/organizations/{OrgB}/applications", token))).StatusCode);

        // The client becomes an app-admin through a role assignment with subject type 'client'.
        await ExecAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'client', @app, 'app-admin', @by)", ("id", Guid.CreateVersion7()), ("org", OrgA), ("app", bot.Id), ("by", Owner));

        var list = await Client("a").SendAsync(Request(HttpMethod.Get, apps, token));
        Assert.Equal(System.Net.HttpStatusCode.OK, list.StatusCode);
        var read = await Client("a").SendAsync(Request(HttpMethod.Get, $"{apps}/{bot.Id}", token));
        Assert.Equal(System.Net.HttpStatusCode.OK, read.StatusCode);

        // What the console would show: the client's role and permissions in this organization, and no platform power.
        var caps = JsonDocument.Parse(await (await Client("a").SendAsync(Request(HttpMethod.Get, "/admin/v1/me/capabilities", token))).Content.ReadAsStringAsync()).RootElement;
        var org = Assert.Single(caps.GetProperty("organizations").EnumerateArray());
        Assert.Equal(["app-admin"], org.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());
        Assert.Contains("app.update", org.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.DoesNotContain("role.assign", org.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(0, caps.GetProperty("platform").GetArrayLength());

        // It can change what app-admin may (with the ETag it read), and the audit actor is the client...
        var patch = Request(HttpMethod.Patch, $"{apps}/{bot.Id}", token, new { name = "Integration bot v2" });
        patch.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag!.Tag);
        var patched = await Client("a").SendAsync(patch);
        Assert.True(patched.StatusCode == System.Net.HttpStatusCode.OK, patched.StatusCode + " " + await patched.Content.ReadAsStringAsync());
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'application.update' AND lower(payload->'actor'->>'Type') = 'client' AND payload->'actor'->>'Id' = @a", ("o", OrgA), ("a", bot.Id.ToString())));

        // AS-APP-24: the client id it sends is the one stored; a second use is a conflict and a reserved one is refused.
        async Task<(System.Net.HttpStatusCode Status, JsonElement Body)> CreateAsync(string clientId)
        {
            var request = Request(HttpMethod.Post, apps, token, new { name = "Chosen", type = "m2m", clientId });
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var response = await Client("a").SendAsync(request);
            return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
        }

        var made = await CreateAsync("orders.api-v2");
        Assert.Equal(System.Net.HttpStatusCode.Created, made.Status);
        Assert.Equal("orders.api-v2", made.Body.GetProperty("application").GetProperty("clientId").GetString());
        var again = await CreateAsync("orders.api-v2");
        Assert.Equal((System.Net.HttpStatusCode.Conflict, "application.client_id_taken"), (again.Status, again.Body.GetProperty("code").GetString()));
        var reserved = await CreateAsync("synvro-admin-console");
        Assert.Equal((System.Net.HttpStatusCode.UnprocessableEntity, "application.client_id_reserved"), (reserved.Status, reserved.Body.GetProperty("code").GetString()));

        // ...but not what it does not hold (role.assign belongs to owners and admins), and never a step-up action: a client cannot satisfy step-up.
        var roles = await Client("a").SendAsync(Request(HttpMethod.Get, $"/admin/v1/organizations/{OrgA}/roles", token)); // role.read is app-admin's
        Assert.True(roles.StatusCode == System.Net.HttpStatusCode.OK, await roles.Content.ReadAsStringAsync());
        var assign = await Client("a").SendAsync(Request(HttpMethod.Put, $"/admin/v1/organizations/{OrgA}/role-assignments", token, new { assignments = new[] { new { subjectType = "user", subjectId = Guid.CreateVersion7(), roleId = "auditor", scopeType = "organization" } } }));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, assign.StatusCode);
        Assert.Equal("authz.denied", JsonDocument.Parse(await assign.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        var createRole = await Client("a").SendAsync(Request(HttpMethod.Post, $"/admin/v1/organizations/{OrgA}/roles", token, new { name = "sneaky" })); // role.manage is held, step-up is not
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, createRole.StatusCode);
        Assert.Equal("auth.step_up_required", JsonDocument.Parse(await createRole.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        var rotate = await Client("a").SendAsync(Request(HttpMethod.Post, $"{apps}/{bot.Id}/credentials", token, new { overlapHours = 0 }));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, rotate.StatusCode);
        Assert.Equal("auth.step_up_required", JsonDocument.Parse(await rotate.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());

        // Removing the role ends the access at once, even though the token is still valid.
        await ExecAsync("DELETE FROM authz.role_assignments WHERE organization_id = @org AND subject_type = 'client' AND subject_id = @app", ("org", OrgA), ("app", bot.Id));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").SendAsync(Request(HttpMethod.Get, apps, token))).StatusCode);
    }

    private async Task<long> CountAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
