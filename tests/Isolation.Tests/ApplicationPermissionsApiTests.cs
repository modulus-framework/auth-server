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
using Synvro.Modules.Authorization.Api;
using Synvro.Modules.Authorization.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-AZ-006: application permissions on a real database with the real RBAC authorizer. Registered, held through a role, refused once removed, protected while held, and isolated per organization.</summary>
[Collection("postgres")]
public sealed class ApplicationPermissionsApiTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();
    private static readonly Guid Reader = Guid.CreateVersion7();
    private static readonly string[] GroupRead = ["group.read"];
    private static readonly string[] GhostRead = ["ghost.read"];
    private static readonly string[] MalformedKeys = ["orders", "role.read", "authz.evaluate", "Orders.read"];

    private sealed class StepUpOk : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    /// <summary>The person the request acts for. The RBAC checks below switch it to a reader without signing anyone in.</summary>
    private sealed class SwitchableActor : ICurrentActor
    {
        public EventActor Actor { get; set; } = new("user", Owner);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-application-permissions";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await SeedAsync(OrgA, Owner, "organization-owner");
        await SeedAsync(OrgB, Owner, "organization-owner");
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
                    s.AddSingleton<Synvro.Modules.UsersCredentials.Contracts.IActiveUserDirectory, EveryoneActive>();
                    s.AddSingleton<IStepUpVerifier, StepUpOk>();
                    s.AddSingleton<SwitchableActor>();
                    s.AddSingleton<ICurrentActor>(sp => sp.GetRequiredService<SwitchableActor>());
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
                    app.UseEndpoints(e => e.MapAuthorizationApi());
                }))
            .StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private async Task SeedAsync(Guid org, Guid user, string role)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'user', @u, @r, @u) ON CONFLICT DO NOTHING", c);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", org);
        cmd.Parameters.AddWithValue("u", user);
        cmd.Parameters.AddWithValue("r", role);
        await cmd.ExecuteNonQueryAsync();
    }

    private HttpClient Client(string organization) => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    private static string Url(Guid org, string tail) => $"/admin/v1/organizations/{org}{tail}";

    private static async Task<(System.Net.HttpStatusCode Status, JsonElement Body, string? ETag)> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), response.Headers.ETag?.Tag);
    }

    private static string? Code(JsonElement body) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var code) ? code.GetString() : null;

    /// <summary>Whether <paramref name="user"/> is allowed <paramref name="permission"/> in organization A, through the real authorizer (FR-AZ-006).</summary>
    private async Task<bool> AllowedAsync(Guid user, string permission)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")));
        scope.ServiceProvider.GetRequiredService<SwitchableActor>().Actor = new EventActor("user", user);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var authorizer = scope.ServiceProvider.GetRequiredService<IPermissionAuthorizer>();
        await unitOfWork.BeginAsync(CancellationToken.None);
        try
        {
            return await authorizer.IsAllowedAsync(permission, CancellationToken.None);
        }
        finally
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            scope.ServiceProvider.GetRequiredService<SwitchableActor>().Actor = new EventActor("user", Owner);
        }
    }

    [Fact]
    [Trait("FR", "FR-AZ-006")]
    [Trait("AS", "AS-AZ-14")]
    [Trait("Category", "Isolation")]
    public async Task A_registered_permission_is_allowed_through_a_role_and_refused_once_the_role_loses_it()
    {
        var a = Client("a");
        var key = "orders.k" + Guid.NewGuid().ToString("N")[..7];
        Assert.Equal(System.Net.HttpStatusCode.Created, (await SendAsync(a, HttpMethod.Post, Url(OrgA, "/permissions"), new { key, description = "Read orders" })).Status);
        Assert.Equal("permission.key_taken", Code((await SendAsync(a, HttpMethod.Post, Url(OrgA, "/permissions"), new { key })).Body));

        var role = await SendAsync(a, HttpMethod.Post, Url(OrgA, "/roles"), new { name = "order-reader", permissions = new[] { key } });
        Assert.Equal(System.Net.HttpStatusCode.Created, role.Status);
        var roleId = role.Body.GetProperty("id").GetString()!;
        await SeedAsync(OrgA, Reader, roleId);

        Assert.True(await AllowedAsync(Reader, key));

        var current = await SendAsync(a, HttpMethod.Get, Url(OrgA, $"/roles/{roleId}"));
        var changed = await SendAsync(a, HttpMethod.Patch, Url(OrgA, $"/roles/{roleId}"), new { permissions = GroupRead }, current.ETag);
        Assert.Equal(System.Net.HttpStatusCode.OK, changed.Status);

        Assert.False(await AllowedAsync(Reader, key));
    }

    [Fact]
    [Trait("FR", "FR-AZ-006")]
    [Trait("AS", "AS-AZ-15")]
    [Trait("Category", "Isolation")]
    public async Task A_key_outside_the_form_or_reserved_is_refused_and_an_unregistered_key_cannot_be_given_to_a_role()
    {
        var a = Client("a");
        foreach (var key in MalformedKeys)
        {
            var refused = await SendAsync(a, HttpMethod.Post, Url(OrgA, "/permissions"), new { key });
            Assert.Equal((System.Net.HttpStatusCode.UnprocessableEntity, "permission.key_invalid"), (refused.Status, Code(refused.Body)));
        }

        var ghost = await SendAsync(a, HttpMethod.Post, Url(OrgA, "/roles"), new { name = "ghost", permissions = GhostRead });
        Assert.Equal((System.Net.HttpStatusCode.UnprocessableEntity, "role.unknown_permission"), (ghost.Status, Code(ghost.Body)));
    }

    [Fact]
    [Trait("FR", "FR-AZ-006")]
    [Trait("AS", "AS-AZ-16")]
    [Trait("Category", "Isolation")]
    public async Task A_permission_still_held_by_a_role_cannot_be_deleted_and_once_released_it_is_gone()
    {
        var a = Client("a");
        var key = "invoices.k" + Guid.NewGuid().ToString("N")[..7];
        Assert.Equal(System.Net.HttpStatusCode.Created, (await SendAsync(a, HttpMethod.Post, Url(OrgA, "/permissions"), new { key })).Status);
        var role = await SendAsync(a, HttpMethod.Post, Url(OrgA, "/roles"), new { name = "approver", permissions = new[] { key } });
        var roleId = role.Body.GetProperty("id").GetString()!;

        var held = await SendAsync(a, HttpMethod.Delete, Url(OrgA, $"/permissions/{key}"));
        Assert.Equal((System.Net.HttpStatusCode.Conflict, "permission.in_use"), (held.Status, Code(held.Body)));

        var current = await SendAsync(a, HttpMethod.Get, Url(OrgA, $"/roles/{roleId}"));
        Assert.Equal(System.Net.HttpStatusCode.OK, (await SendAsync(a, HttpMethod.Patch, Url(OrgA, $"/roles/{roleId}"), new { permissions = GroupRead }, current.ETag)).Status);

        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await SendAsync(a, HttpMethod.Delete, Url(OrgA, $"/permissions/{key}"))).Status);
        var again = await SendAsync(a, HttpMethod.Delete, Url(OrgA, $"/permissions/{key}"));
        Assert.Equal((System.Net.HttpStatusCode.NotFound, "permission.not_found"), (again.Status, Code(again.Body)));
        Assert.DoesNotContain(key, (await SendAsync(a, HttpMethod.Get, Url(OrgA, "/permissions"))).Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()));
    }

    [Fact]
    [Trait("FR", "FR-AZ-006")]
    [Trait("AS", "AS-AZ-14")]
    [Trait("Category", "Isolation")]
    public async Task Permissions_belong_to_their_organization_and_one_key_can_be_registered_in_each()
    {
        var key = "reports.k" + Guid.NewGuid().ToString("N")[..7];
        Assert.Equal(System.Net.HttpStatusCode.Created, (await SendAsync(Client("a"), HttpMethod.Post, Url(OrgA, "/permissions"), new { key })).Status);
        Assert.Equal(System.Net.HttpStatusCode.Created, (await SendAsync(Client("b"), HttpMethod.Post, Url(OrgB, "/permissions"), new { key })).Status);

        var listedB = await SendAsync(Client("b"), HttpMethod.Get, Url(OrgB, "/permissions"));
        Assert.Single(listedB.Body.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == key);

        var otherOrganization = await SendAsync(Client("b"), HttpMethod.Get, Url(OrgA, "/permissions"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, otherOrganization.Status);
    }
}
