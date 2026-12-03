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

/// <summary>The admin HTTP API of module 013 on a real database with the real RBAC authorizer (FR-AZ-001): roles, assignments, isolation and the grant ceiling.</summary>
[Collection("postgres")]
public sealed class RolesApiTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();
    private static readonly Guid Reader = Guid.CreateVersion7();

    private sealed class StepUpOk : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class OwnerActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Owner);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-roles-api";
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
                    s.AddSingleton<ICurrentActor, OwnerActor>();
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

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-01")]
    [Trait("Category", "Isolation")]
    public async Task Roles_are_created_listed_and_read_only_inside_their_own_organization()
    {
        var a = Client("a");
        var name = $"auditor-{Guid.NewGuid():N}";
        var created = await a.PostAsJsonAsync(Url(OrgA, "/roles"), new { name, permissions = (string[])["user.read"] });
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        var role = await JsonAsync(created);
        var id = role.GetProperty("id").GetString()!;
        Assert.Equal(Url(OrgA, $"/roles/{id}"), created.Headers.Location!.ToString());

        var read = await JsonAsync(await a.GetAsync(Url(OrgA, $"/roles/{id}")));
        Assert.Equal(name, read.GetProperty("name").GetString());
        Assert.False(read.GetProperty("builtIn").GetBoolean());

        var list = await JsonAsync(await a.GetAsync(Url(OrgA, "/roles")));
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(items, i => i.GetProperty("id").GetString() == id);
        Assert.Contains(items, i => i.GetProperty("id").GetString() == "organization-owner" && i.GetProperty("builtIn").GetBoolean());

        // Another organization neither sees the role nor reaches this one's routes.
        var b = Client("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await b.GetAsync(Url(OrgA, $"/roles/{id}"))).StatusCode);
        // In its own organization the actor has no role, so deny by default applies (403), and the role is not visible either way.
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await b.GetAsync(Url(OrgB, $"/roles/{id}"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await b.PostAsJsonAsync(Url(OrgA, "/roles"), new { name = "x" })).StatusCode);
        
        // The same name twice is a conflict; a permission outside the catalogue is refused.
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await a.PostAsJsonAsync(Url(OrgA, "/roles"), new { name })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.PostAsJsonAsync(Url(OrgA, "/roles"), new { name = "bad-" + name, permissions = (string[])["no.such.permission"] })).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-01")]
    [Trait("Category", "Isolation")]
    public async Task The_roles_a_subject_holds_are_read_only_inside_their_own_organization_and_with_role_read()
    {
        var a = Client("a");
        var user = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await SeedAsync(OrgA, user, "auditor");
        await SeedAsync(OrgB, other, "auditor");

        async Task<string[]> RolesAsync(string query) =>
            [.. (await JsonAsync(await a.GetAsync(Url(OrgA, "/role-assignments?" + query)))).GetProperty("assignments").EnumerateArray().Select(x => x.GetProperty("roleRef").GetString()!)];

        Assert.Equal(["auditor"], await RolesAsync($"subjectId={user}"));
        Assert.Equal(["auditor"], await RolesAsync($"subjectType=user&subjectId={user}"));
        Assert.Empty(await RolesAsync($"subjectType=client&subjectId={user}"));
        Assert.Empty(await RolesAsync($"subjectId={other}"));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.GetAsync(Url(OrgA, "/role-assignments"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.GetAsync(Url(OrgA, "/role-assignments?subjectId=x"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.GetAsync(Url(OrgA, $"/role-assignments?subjectType=group&subjectId={user}"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await a.GetAsync(Url(OrgB, $"/role-assignments?subjectId={other}"))).StatusCode);
        // The caller holds nothing in organization B.
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("b").GetAsync(Url(OrgB, $"/role-assignments?subjectId={other}"))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-02")]
    [Trait("AS", "AS-AZ-13")]
    public async Task Role_assignments_are_replaced_as_a_set_and_the_last_owner_stays()
    {
        var a = Client("a");
        var user = Guid.CreateVersion7();
        var name = $"viewer-{Guid.NewGuid():N}";
        var custom = (await JsonAsync(await a.PostAsJsonAsync(Url(OrgA, "/roles"), new { name, permissions = (string[])["user.read"] }))).GetProperty("id").GetString()!;

        static object Body(Guid subject, params string[] roles) => new { assignments = roles.Select(r => new { subjectType = "user", subjectId = subject, roleId = r, scopeType = "organization" }).ToArray() };

        var first = await PutRolesAsync(a, OrgA, Body(user, custom, "auditor"));
        Assert.Equal(System.Net.HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(2, await CountAsync(OrgA, user));

        // Replacing with a smaller set removes the rest.
        Assert.Equal(System.Net.HttpStatusCode.OK, (await PutRolesAsync(a, OrgA, Body(user, custom))).StatusCode);
        Assert.Equal(1, await CountAsync(OrgA, user));

        // A save from an earlier version is refused; an empty set with the subject named removes every role (AS-AZ-13).
        Assert.Equal(System.Net.HttpStatusCode.PreconditionFailed, (await PutRolesAsync(a, OrgA, Body(user, "auditor"), first.Headers.ETag!.Tag + "x")).StatusCode);
        var now = (await a.GetAsync(Url(OrgA, $"/role-assignments?subjectId={user}"))).Headers.ETag!.Tag;
        using (var clear = new HttpRequestMessage(HttpMethod.Put, Url(OrgA, $"/role-assignments?subjectId={user}")) { Content = System.Net.Http.Json.JsonContent.Create(new { assignments = Array.Empty<object>() }) })
        {
            clear.Headers.TryAddWithoutValidation("If-Match", now);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await a.SendAsync(clear)).StatusCode);
        }

        Assert.Equal(0, await CountAsync(OrgA, user));
        Assert.Equal(System.Net.HttpStatusCode.OK, (await PutRolesAsync(a, OrgA, Body(user, custom))).StatusCode);

        // Unknown roles, an empty list and an organization where the actor holds no role are all refused; nothing changes.
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await PutRolesAsync(a, OrgA, Body(user, Guid.CreateVersion7().ToString()))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PutRolesAsync(a, OrgA, new { assignments = Array.Empty<object>() })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await PutRolesAsync(Client("b"), OrgB, Body(user, custom))).StatusCode);
        Assert.Equal(1, await CountAsync(OrgA, user));

        // The only owner cannot be stripped of the owner role.
        var strip = await PutRolesAsync(a, OrgA, Body(Owner, custom));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, strip.StatusCode);
        Assert.Equal("owner.last_owner", (await JsonAsync(strip)).GetProperty("code").GetString());

        // All or nothing: the refused replacement did not add the custom role either, and the owner role is still held.
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var held = new NpgsqlCommand("SELECT role_ref FROM authz.role_assignments WHERE organization_id = @o AND subject_id = @u", c);
        held.Parameters.AddWithValue("o", OrgA);
        held.Parameters.AddWithValue("u", Owner);
        var refs = new List<string>();
        await using (var reader = await held.ExecuteReaderAsync()) { while (await reader.ReadAsync()) { refs.Add(reader.GetString(0)); } }
        Assert.Contains("organization-owner", refs);
        Assert.DoesNotContain(custom, refs);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-01")]
    public async Task Custom_roles_are_renamed_repermissioned_reparented_and_deleted_unless_in_use()
    {
        var a = Client("a");
        var name = $"ops-{Guid.NewGuid():N}";
        var id = (await JsonAsync(await a.PostAsJsonAsync(Url(OrgA, "/roles"), new { name, permissions = (string[])["user.read"] }))).GetProperty("id").GetString()!;
        var other = (await JsonAsync(await a.PostAsJsonAsync(Url(OrgA, "/roles"), new { name = name + "-2" }))).GetProperty("id").GetString()!;

        async Task<string> ETagAsync(string role) => (await a.GetAsync(Url(OrgA, $"/roles/{role}"))).Headers.ETag!.Tag;
        Task<HttpResponseMessage> PatchAsync(HttpClient client, Guid org, string role, string body, string? etag)
        {
            var request = new HttpRequestMessage(HttpMethod.Patch, Url(org, $"/roles/{role}")) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            if (etag is not null) { request.Headers.TryAddWithoutValidation("If-Match", etag); }
            return client.SendAsync(request);
        }

        // Merge: the name changes, the permissions stay; then the permissions change, the name stays. Every success moves the ETag.
        var first = await ETagAsync(id);
        var renamed = await PatchAsync(a, OrgA, id, JsonSerializer.Serialize(new { name = name + "-renamed" }), first);
        Assert.Equal(System.Net.HttpStatusCode.OK, renamed.StatusCode);
        var second = renamed.Headers.ETag!.Tag;
        Assert.NotEqual(first, second);
        var role = await JsonAsync(renamed);
        Assert.Equal(name + "-renamed", role.GetProperty("name").GetString());
        Assert.Equal(["user.read"], role.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).ToArray());
        Assert.False(role.TryGetProperty("rowVersion", out _));
        var repermissioned = await PatchAsync(a, OrgA, id, JsonSerializer.Serialize(new { permissions = (string[])["user.read", "app.read"] }), second);
        var third = repermissioned.Headers.ETag!.Tag;
        var body = await JsonAsync(repermissioned);
        Assert.Equal(name + "-renamed", body.GetProperty("name").GetString());
        Assert.Equal(2, body.GetProperty("permissions").GetArrayLength());

        // Optimistic concurrency: a stale ETag is 409, a missing one 422; nothing changes.
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PatchAsync(a, OrgA, id, """{"name":"lost"}""", first)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(a, OrgA, id, """{"name":"no header"}""", null)).StatusCode);

        // The parent can be set, changed and removed (explicit null); a cycle and an unknown parent are refused.
        var withParent = await PatchAsync(a, OrgA, id, JsonSerializer.Serialize(new { parentRoleId = other }), third);
        Assert.Equal(System.Net.HttpStatusCode.OK, withParent.StatusCode);
        Assert.Equal(other, (await JsonAsync(withParent)).GetProperty("parentId").GetString());
        var fourth = withParent.Headers.ETag!.Tag;
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(a, OrgA, other, JsonSerializer.Serialize(new { parentRoleId = id }), await ETagAsync(other))).StatusCode); // cycle
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(a, OrgA, id, JsonSerializer.Serialize(new { parentRoleId = Guid.CreateVersion7() }), fourth)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(a, OrgA, id, JsonSerializer.Serialize(new { parentRoleId = id }), fourth)).StatusCode); // own parent
        var cleared = await PatchAsync(a, OrgA, id, """{"parentRoleId":null}""", fourth);
        Assert.Equal(System.Net.HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await JsonAsync(cleared)).GetProperty("parentId").ValueKind);
        var current = cleared.Headers.ETag!.Tag;

        // Refusals change nothing: empty patch, a name already used, a permission outside the catalogue, a built-in role, an unknown role.
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(a, OrgA, id, "{}", current)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PatchAsync(a, OrgA, id, JsonSerializer.Serialize(new { name = name + "-2" }), current)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(a, OrgA, id, """{"permissions":["no.such.permission"]}""", current)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PatchAsync(a, OrgA, "auditor", """{"name":"x"}""", "\"1\"")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await a.DeleteAsync(Url(OrgA, "/roles/auditor"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await PatchAsync(a, OrgA, Guid.CreateVersion7().ToString(), """{"name":"x"}""", "\"1\"")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await a.DeleteAsync(Url(OrgA, $"/roles/{Guid.CreateVersion7()}"))).StatusCode);
        Assert.Equal(2, (await JsonAsync(await a.GetAsync(Url(OrgA, $"/roles/{id}")))).GetProperty("permissions").GetArrayLength());

        // Another organization cannot change or delete it, by host or by route.
        var b = Client("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await PatchAsync(b, OrgA, id, """{"name":"x"}""", current)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await b.DeleteAsync(Url(OrgA, $"/roles/{id}"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await b.DeleteAsync(Url(OrgB, $"/roles/{id}"))).StatusCode);

        // A role someone holds cannot be deleted; a parent of another role cannot either; once free, it can.
        var holder = Guid.CreateVersion7();
        await SeedAsync(OrgA, holder, id);
        var inUse = await a.DeleteAsync(Url(OrgA, $"/roles/{id}"));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, inUse.StatusCode);
        Assert.Equal("role.in_use", (await JsonAsync(inUse)).GetProperty("code").GetString());
        await using (var c = await pg.Migrator.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("DELETE FROM authz.role_assignments WHERE role_ref = @r", c))
        {
            cmd.Parameters.AddWithValue("r", id);
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.Equal(System.Net.HttpStatusCode.OK, (await PatchAsync(a, OrgA, id, JsonSerializer.Serialize(new { parentRoleId = other }), current)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await a.DeleteAsync(Url(OrgA, $"/roles/{other}"))).StatusCode); // `id` inherits from it
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await a.DeleteAsync(Url(OrgA, $"/roles/{id}"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await a.GetAsync(Url(OrgA, $"/roles/{id}"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await a.DeleteAsync(Url(OrgA, $"/roles/{other}"))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-01")]
    public async Task Roles_are_listed_in_pages_built_in_first_then_custom_without_gaps_or_repeats()
    {
        var a = Client("a");
        var created = new List<string>();
        for (var n = 0; n < 5; n++)
        {
            created.Add((await JsonAsync(await a.PostAsJsonAsync(Url(OrgA, "/roles"), new { name = $"paged-{n}-{Guid.NewGuid():N}" }))).GetProperty("id").GetString()!);
        }

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await JsonAsync(await a.GetAsync(Url(OrgA, "/roles?limit=4" + (cursor is null ? string.Empty : "&cursor=" + cursor))));
            Assert.InRange(page.GetProperty("items").GetArrayLength(), 1, 4);
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!));
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            pages++;
        }
        while (cursor is not null && pages < 100);

        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.All(created, id => Assert.Contains(id, seen));
        Assert.Contains("organization-owner", seen);
        Assert.True(pages > 2);
        // Built-in roles come first.
        Assert.True(seen.IndexOf("organization-owner") < seen.IndexOf(created[0]));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.GetAsync(Url(OrgA, "/roles?cursor=%25%25"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("b").GetAsync(Url(OrgA, "/roles"))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-01")]
    public async Task My_capabilities_list_the_callers_roles_and_permissions_in_the_requested_organization_only()
    {
        var response = await Client("a").GetAsync("/admin/v1/me/capabilities");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        var org = Assert.Single(body.GetProperty("organizations").EnumerateArray());
        Assert.Equal(OrgA, org.GetProperty("organizationId").GetGuid());
        Assert.Contains("organization-owner", org.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
        Assert.Contains("role.manage", org.GetProperty("permissions").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(0, body.GetProperty("platform").GetArrayLength()); // not a platform administrator
        var etag = response.Headers.ETag!.Tag;
        Assert.Equal(etag, (await Client("a").GetAsync("/admin/v1/me/capabilities")).Headers.ETag!.Tag); // same access, same ETag
        Assert.NotEqual(etag, (await Client("b").GetAsync("/admin/v1/me/capabilities")).Headers.ETag!.Tag);

        // In an organization where the actor holds no role the answer is empty, not an error, and never shows the other organization's roles.
        var other = await JsonAsync(await Client("b").GetAsync("/admin/v1/me/capabilities"));
        var orgB = Assert.Single(other.GetProperty("organizations").EnumerateArray());
        Assert.Equal(OrgB, orgB.GetProperty("organizationId").GetGuid());
        Assert.Equal(0, orgB.GetProperty("roles").GetArrayLength());
        Assert.Equal(0, orgB.GetProperty("permissions").GetArrayLength());
    }

    [Fact]
    [Trait("FR", "FR-API-002")]
    [Trait("AS", "AS-AZ-02")]
    public async Task An_integration_client_holds_roles_as_a_client_subject_and_a_user_with_the_same_id_does_not()
    {
        var application = Guid.CreateVersion7();
        var body = new { assignments = new[] { new { subjectType = "client", subjectId = application, roleId = "auditor", scopeType = "organization" } } };
        Assert.Equal(System.Net.HttpStatusCode.OK, (await PutRolesAsync(Client("a"), OrgA, body)).StatusCode);

        var directory = _host.Services.GetRequiredService<Synvro.Modules.Authorization.Application.ISubjectRoleDirectory>();
        Assert.Equal(["auditor"], await directory.RoleIdsAsync(OrgA, new EventActor("client", application), default));
        Assert.Empty(await directory.RoleIdsAsync(OrgA, new EventActor("user", application), default));
        Assert.Empty(await directory.RoleIdsAsync(OrgB, new EventActor("client", application), default));

        // The client's roles can be replaced like a user's.
        var none = new { assignments = new[] { new { subjectType = "client", subjectId = application, roleId = "app-admin", scopeType = "organization" } } };
        Assert.Equal(System.Net.HttpStatusCode.OK, (await PutRolesAsync(Client("a"), OrgA, none)).StatusCode);
        Assert.Equal(["app-admin"], await directory.RoleIdsAsync(OrgA, new EventActor("client", application), default));
    }

    /// <summary>Reads the subject's version first, as a client does; a caller who may not read sends a version that matches nothing.</summary>
    private static async Task<HttpResponseMessage> PutRolesAsync(HttpClient client, Guid org, object body, string? ifMatch = null)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToElement(body, System.Text.Json.JsonSerializerOptions.Web);
        var entries = json.GetProperty("assignments");
        var query = "";
        if (entries.GetArrayLength() > 0)
        {
            var type = entries[0].TryGetProperty("subjectType", out var t) ? t.GetString() : "user";
            query = $"?subjectType={type}&subjectId={entries[0].GetProperty("subjectId").GetString()}";
        }

        using var read = await client.GetAsync(Url(org, "/role-assignments" + query));
        using var request = new HttpRequestMessage(HttpMethod.Put, Url(org, "/role-assignments")) { Content = System.Net.Http.Json.JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch ?? read.Headers.ETag?.Tag ?? "\"none\"");
        return await client.SendAsync(request);
    }

    private async Task<long> CountAsync(Guid org, Guid user)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND subject_id = @u", c);
        cmd.Parameters.AddWithValue("o", org);
        cmd.Parameters.AddWithValue("u", user);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
