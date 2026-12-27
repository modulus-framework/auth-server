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

/// <summary>The policy routes of module 013 on a real database with the real RBAC authorizer (FR-AZ-003): the draft, test, publish and rollback lifecycle, and isolation.</summary>
[Collection("postgres")]
public sealed class PoliciesApiTests(PostgresFixture pg) : IAsyncLifetime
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
        public string Id => "it-policies-api";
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

    private static object Definition(string key, string department = "sales") => new
    {
        schema = 1,
        id = key,
        effect = "allow",
        target = new { permissions = (string[])["orders.read"], resources = (string[])["orders"] },
        condition = new { eq = new object[] { new { attr = "subject.department_id" }, department } },
    };

    private static object Fixtures(string allowed) => new
    {
        fixtures = new object[]
        {
            new { name = "member", action = "orders.read", subject = new { department_id = allowed }, resource = new { type = "orders" }, expect = "allow" },
            new { name = "stranger", action = "orders.read", resource = new { type = "orders" }, expect = "deny" },
        },
    };

    private static async Task<(System.Net.HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null, string? ifMatch = null)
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
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", OrgA);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string? Code(JsonElement body) => body.GetProperty("code").GetString();

    [Fact]
    [Trait("FR", "FR-AZ-003")]
    [Trait("AS", "AS-AZ-07")]
    [Trait("Category", "Isolation")]
    public async Task A_policy_is_published_only_after_its_fixtures_pass_and_a_rollback_is_a_new_version()
    {
        var a = Client("a");
        var key = "orders-" + Guid.NewGuid().ToString("N");
        var created = await SendAsync(a, HttpMethod.Post, Url(OrgA, "/policies"), new { key, description = "Own department" });
        Assert.Equal(System.Net.HttpStatusCode.Created, created.Status);
        var policy = Url(OrgA, $"/policies/{created.Body.GetProperty("id").GetGuid()}");

        var draft = await SendAsync(a, HttpMethod.Post, policy + "/versions", new { definition = Definition(key) });
        Assert.Equal((System.Net.HttpStatusCode.Created, 1, "Draft"), (draft.Status, draft.Body.GetProperty("version").GetInt32(), draft.Body.GetProperty("state").GetString()));
        Assert.Equal("policy.not_tested", Code((await SendAsync(a, HttpMethod.Post, policy + "/versions/1:publish")).Body));

        var failing = await SendAsync(a, HttpMethod.Post, policy + "/versions/1:test", Fixtures("hr"));
        Assert.False(failing.Body.GetProperty("passed").GetBoolean());
        Assert.Equal("policy.not_tested", Code((await SendAsync(a, HttpMethod.Post, policy + "/versions/1:publish")).Body));

        var passing = await SendAsync(a, HttpMethod.Post, policy + "/versions/1:test", Fixtures("sales"));
        Assert.True(passing.Body.GetProperty("passed").GetBoolean(), passing.Body.ToString());
        var published = await SendAsync(a, HttpMethod.Post, policy + "/versions/1:publish");
        Assert.Equal((System.Net.HttpStatusCode.OK, "Published"), (published.Status, published.Body.GetProperty("state").GetString()));
        Assert.Equal("policy.not_published", Code((await SendAsync(a, HttpMethod.Post, policy + "/versions/1:rollback")).Body));

        await SendAsync(a, HttpMethod.Post, policy + "/versions", new { definition = Definition(key, "hr") });
        await SendAsync(a, HttpMethod.Post, policy + "/versions/2:test", Fixtures("hr"));
        await SendAsync(a, HttpMethod.Post, policy + "/versions/2:publish");
        var back = await SendAsync(a, HttpMethod.Post, policy + "/versions/1:rollback");

        Assert.Equal((System.Net.HttpStatusCode.OK, 3, "Published"), (back.Status, back.Body.GetProperty("version").GetInt32(), back.Body.GetProperty("state").GetString()));
        Assert.Equal(draft.Body.GetProperty("hash").GetString(), back.Body.GetProperty("hash").GetString());
        Assert.Equal(3, (await SendAsync(a, HttpMethod.Get, policy)).Body.GetProperty("activeVersion").GetInt32());
        var id = policy[(policy.LastIndexOf('/') + 1)..];
        Assert.Equal("1:Superseded,2:Superseded,3:Published", await ScalarAsync($"SELECT string_agg(version || ':' || state, ',' ORDER BY version) FROM authz.policy_versions WHERE organization_id = @o AND policy_id = '{id}'"));
        Assert.Equal("2", await ScalarAsync($"SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'policy.published' AND payload::text LIKE '%{id}%'"));
    }

    [Fact]
    [Trait("FR", "FR-AZ-005")]
    [Trait("AS", "AS-AZ-10")]
    [Trait("Category", "Isolation")]
    public async Task Policies_are_reached_only_inside_their_own_organization_and_cannot_name_another()
    {
        var a = Client("a");
        var b = Client("b");
        var key = "p-" + Guid.NewGuid().ToString("N");
        var created = await SendAsync(a, HttpMethod.Post, Url(OrgA, "/policies"), new { key });
        var id = created.Body.GetProperty("id").GetGuid();
        var policy = Url(OrgA, $"/policies/{id}");

        Assert.Equal("policy.key_taken", Code((await SendAsync(a, HttpMethod.Post, Url(OrgA, "/policies"), new { key })).Body));
        Assert.Equal("policy.key_invalid", Code((await SendAsync(a, HttpMethod.Post, Url(OrgA, "/policies"), new { key = "No spaces" })).Body));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await SendAsync(b, HttpMethod.Get, policy)).Status);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await SendAsync(b, HttpMethod.Get, Url(OrgB, $"/policies/{id}"))).Status);

        var foreign = new
        {
            schema = 1,
            id = key,
            effect = "allow",
            target = new { permissions = (string[])["orders.read"], resources = (string[])["orders"] },
            condition = new { eq = new object[] { new { attr = "resource.organization_id" }, OrgB.ToString() } },
        };
        Assert.Equal("policy.invalid", Code((await SendAsync(a, HttpMethod.Post, policy + "/versions", new { definition = foreign })).Body));
        Assert.Equal("policy.invalid", Code((await SendAsync(a, HttpMethod.Post, policy + "/versions", new { definition = Definition("another-key") })).Body));
        Assert.Equal("policy.version_not_found", Code((await SendAsync(a, HttpMethod.Post, policy + "/versions/1:publish")).Body));

        var read = await a.GetAsync(policy);
        var etag = read.Headers.ETag!.Tag;
        Assert.Equal("policy.if_match_required", Code((await SendAsync(a, HttpMethod.Patch, policy, new { key, description = "d" })).Body));
        var changed = await SendAsync(a, HttpMethod.Patch, policy, new { key, description = "d" }, etag);
        Assert.Equal("d", changed.Body.GetProperty("description").GetString());
        Assert.Equal("policy.stale_version", Code((await SendAsync(a, HttpMethod.Patch, policy, new { key, description = "e" }, etag)).Body));
        Assert.Equal("policy.key_immutable", Code((await SendAsync(a, HttpMethod.Patch, policy, new { key = "renamed", description = "e" }, changed.Status == System.Net.HttpStatusCode.OK ? "\"2\"" : etag)).Body));

        var list = await SendAsync(a, HttpMethod.Get, Url(OrgA, "/policies?limit=100"));
        Assert.Contains(list.Body.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == id);

        await SendAsync(a, HttpMethod.Post, policy + "/versions", new { definition = Definition(key) });
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await SendAsync(a, HttpMethod.Delete, policy)).Status);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await SendAsync(a, HttpMethod.Get, policy)).Status);
        Assert.Equal("0", await ScalarAsync($"SELECT count(*) FROM authz.policy_versions WHERE organization_id = @o AND policy_id = '{id}'"));
    }
}
