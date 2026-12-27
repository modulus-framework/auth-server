using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UnitsGroups.Api;
using Synvro.Modules.UnitsGroups.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The admin API of module 005 over HTTP, on a real database (FR-ORG-001, AS-ORG-01, AS-ORG-02).</summary>
[Collection("postgres")]
public sealed class UnitsApiTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier
    {
        public HashSet<string> Denied { get; } = [];

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(!Denied.Contains(permission));

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class AllowRoles : IRoleGrantGate
    {
        public Task<Result> CheckUnitAdminAsync(Guid unitId, CancellationToken cancellationToken) => Task.FromResult(Result.Success());

        public Task<Result> CheckAsync(IReadOnlyCollection<string> gained, IReadOnlyCollection<string> lost, CancellationToken ct) => Task.FromResult(Result.Success());
    }

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-units-api";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    /// <summary>The users of the organizations of this test: only these exist (module 004 answers in the real host).</summary>
    private sealed class Users : IUserDirectory
    {
        public HashSet<(Guid Organization, Guid User)> Known { get; } = [];

        public Task<bool> ExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(Known.Contains((organizationId, userId)));
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;
    private readonly Allow _allow = new();
    private readonly Users _users = new();
    private readonly Mailbox _mail = new();

    private sealed class Mailbox : Synvro.Modules.Notifications.Contracts.INotificationSender
    {
        public int Queued;

        public Task<bool> EnqueueAsync(Synvro.Modules.Notifications.Contracts.NotificationRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Queued);
            return Task.FromResult(true);
        }
    }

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
                    s.AddUnitsGroupsModule();
                    s.AddSingleton<IRoleGrantGate, AllowRoles>(); // the real gate of module 013 is exercised by GroupRoleTests
                    s.AddSingleton<IUserDirectory>(_users);
                    s.AddSingleton<IPermissionAuthorizer>(_allow);
                    s.AddSingleton<IStepUpVerifier>(_allow);
                    s.AddSingleton<ICurrentActor, Admin>();
                    s.AddSingleton<ICorrelationContext, Correlation>();
                    s.AddSingleton<IClock, UtcClock>();
                    s.AddSingleton<Synvro.Modules.Notifications.Contracts.INotificationSender>(_mail); // the PostgreSQL idempotency store is the registered one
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
                    app.UseEndpoints(e => e.MapUnitsApi());
                }))
            .StartAsync();

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient Client(string organization = "a") => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    private static string Url(Guid org, string tail = "") => $"/admin/v1/organizations/{org}/units{tail}";

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<(Guid Id, string ETag)> CreateAsync(HttpClient client, Guid org, string name, Guid? parent = null)
    {
        var response = await client.PostAsync(Url(org), Json(JsonSerializer.Serialize(new { name, parentId = parent })));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal($"{Url(org)}/{body.GetProperty("id").GetGuid()}", response.Headers.Location!.OriginalString);
        return (body.GetProperty("id").GetGuid(), (await client.GetAsync(Url(org, "/" + body.GetProperty("id").GetGuid()))).Headers.ETag!.Tag);
    }

    private static HttpRequestMessage Patch(Guid org, Guid id, string json, string? ifMatch) =>
        new(HttpMethod.Patch, Url(org, "/" + id)) { Content = Json(json), Headers = { { "If-Match", ifMatch ?? string.Empty } } };

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-01")]
    public async Task A_unit_is_created_read_listed_and_a_sixth_level_is_refused_with_422()
    {
        var client = Client();
        var (root, _) = await CreateAsync(client, OrgA, "Root " + Guid.NewGuid().ToString("N")[..6]);
        var (child, _) = await CreateAsync(client, OrgA, "Child", root);

        var read = await client.GetAsync(Url(OrgA, "/" + child));
        var body = await BodyAsync(read);

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(root, body.GetProperty("parentId").GetGuid());
        Assert.Equal(2, body.GetProperty("depth").GetInt32());
        Assert.Equal("Active", body.GetProperty("status").GetString());
        Assert.True(body.TryGetProperty("createdAt", out _));
        Assert.StartsWith("\"", read.Headers.ETag!.Tag, StringComparison.Ordinal);

        var listed = await BodyAsync(await client.GetAsync(Url(OrgA)));
        Assert.Contains(listed.GetProperty("items").EnumerateArray(), u => u.GetProperty("id").GetGuid() == child);

        var deep = child;
        for (var level = 3; level <= 5; level++)
        {
            deep = (await CreateAsync(client, OrgA, "L" + level, deep)).Id;
        }

        var sixth = await client.PostAsync(Url(OrgA), Json(JsonSerializer.Serialize(new { name = "L6", parentId = deep })));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, sixth.StatusCode);
        Assert.Equal("unit.too_deep", (await BodyAsync(sixth)).GetProperty("code").GetString());
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task The_list_is_paged_by_cursor_without_repeats()
    {
        var client = Client("b");
        var made = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            made.Add((await CreateAsync(client, OrgB, $"P{i}-{Guid.NewGuid():N}"[..12])).Id);
        }

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await BodyAsync(await client.GetAsync(Url(OrgB) + "?limit=2" + (cursor is null ? string.Empty : "&cursor=" + cursor)));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(u => u.GetProperty("id").GetGuid()));
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);

        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.All(made, id => Assert.Contains(id, seen));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.GetAsync(Url(OrgB) + "?cursor=not-a-cursor")).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task A_patch_needs_the_current_etag_and_changes_name_parent_and_status_together_or_not_at_all()
    {
        var client = Client();
        var (a, tagA) = await CreateAsync(client, OrgA, "PA " + Guid.NewGuid().ToString("N")[..6]);
        var (b, _) = await CreateAsync(client, OrgA, "PB " + Guid.NewGuid().ToString("N")[..6]);

        var missing = await client.SendAsync(Patch(OrgA, a, """{"name":"x"}""", null));
        var empty = await client.SendAsync(Patch(OrgA, a, "{}", tagA));
        var stale = await client.SendAsync(Patch(OrgA, a, """{"name":"x"}""", "\"999\""));
        var all = await client.SendAsync(Patch(OrgA, a, $$"""{"name":"Renamed {{a.ToString("N")[..6]}}","parentId":"{{b}}","status":"Disabled"}""", tagA));
        var body = await BodyAsync(all);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Equal(b, body.GetProperty("parentId").GetGuid());
        Assert.Equal("Disabled", body.GetProperty("status").GetString());
        Assert.NotEqual(tagA, all.Headers.ETag!.Tag);

        // The old tag is stale now; the new one works. A null parent moves the unit to the top.
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(Patch(OrgA, a, """{"name":"again"}""", tagA))).StatusCode);
        var top = await client.SendAsync(Patch(OrgA, a, """{"parentId":null}""", all.Headers.ETag!.Tag));
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.Equal(1, (await BodyAsync(top)).GetProperty("depth").GetInt32());

        // A refused part refuses the whole request: the name stays.
        var (c, tagC) = await CreateAsync(client, OrgA, "PC " + Guid.NewGuid().ToString("N")[..6]);
        var cycle = await client.SendAsync(Patch(OrgA, c, $$"""{"name":"Half done","parentId":"{{c}}"}""", tagC));
        Assert.Equal(HttpStatusCode.Conflict, cycle.StatusCode);
        Assert.StartsWith("PC ", (await BodyAsync(await client.GetAsync(Url(OrgA, "/" + c)))).GetProperty("name").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-02")]
    public async Task The_route_organization_must_be_the_hosts_and_another_organization_sees_no_unit_of_this_one()
    {
        var a = Client("a");
        var b = Client("b");
        var (unit, tag) = await CreateAsync(a, OrgA, "Hidden " + Guid.NewGuid().ToString("N")[..6]);

        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(Url(OrgA, "/" + unit))).StatusCode);             // A's route on B's host
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(Url(OrgB, "/" + unit))).StatusCode);             // B's own route cannot see A's unit
        Assert.Equal(HttpStatusCode.NotFound, (await b.SendAsync(Patch(OrgB, unit, """{"name":"Stolen"}""", tag))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync(Url(OrgA), Json("""{"name":"Into A"}"""))).StatusCode);
        Assert.DoesNotContain((await BodyAsync(await b.GetAsync(Url(OrgB)))).GetProperty("items").EnumerateArray(), u => u.GetProperty("id").GetGuid() == unit);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    public async Task Without_the_permission_every_call_is_refused_with_403()
    {
        var client = Client();
        var (unit, tag) = await CreateAsync(client, OrgA, "Locked " + Guid.NewGuid().ToString("N")[..6]);
        foreach (var permission in new[] { "unit.read", "unit.create", "unit.update" })
        {
            _allow.Denied.Add(permission);
        }

        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(OrgA, "/" + unit))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url(OrgA))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(Url(OrgA), Json("""{"name":"No"}"""))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Patch(OrgA, unit, """{"name":"No"}""", tag))).StatusCode);
        }
        finally
        {
            _allow.Denied.Clear();
        }
    }

    [Fact]
    [Trait("FR", "FR-ORG-002")]
    public async Task Members_are_added_listed_and_removed_over_HTTP()
    {
        var client = Client();
        var (unit, _) = await CreateAsync(client, OrgA, "Team " + Guid.NewGuid().ToString("N")[..6]);
        var user = Guid.CreateVersion7();
        _users.Known.Add((OrgA, user));
        var url = Url(OrgA, $"/{unit}/members");

        var added = await client.PostAsync(url, Json($$"""{"userId":"{{user}}","role":"member"}"""));
        var again = await client.PostAsync(url, Json($$"""{"userId":"{{user}}","role":"unit-admin"}"""));
        var unknown = await client.PostAsync(url, Json($$"""{"userId":"{{Guid.CreateVersion7()}}","role":"member"}"""));
        var badRole = await client.PostAsync(url, Json($$"""{"userId":"{{user}}","role":"god"}"""));
        var listed = await BodyAsync(await client.GetAsync(url));

        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        Assert.Equal($"{url}?userId={user}", added.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badRole.StatusCode);
        var member = Assert.Single(listed.GetProperty("items").EnumerateArray());
        Assert.Equal(user, member.GetProperty("userId").GetGuid());
        Assert.Equal("unit-admin", member.GetProperty("role").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}?userId={user}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}?userId={user}")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.DeleteAsync(url)).StatusCode); // the user is required
        Assert.Empty((await BodyAsync(await client.GetAsync(url))).GetProperty("items").EnumerateArray());

        _allow.Denied.Add("unit.member.manage");
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(url, Json($$"""{"userId":"{{user}}","role":"member"}"""))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"{url}?userId={user}")).StatusCode);
        }
        finally
        {
            _allow.Denied.Clear();
        }

        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").GetAsync(Url(OrgA, $"/{unit}/members"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").GetAsync(Url(OrgB, $"/{unit}/members"))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-ORG-001")]
    [Trait("AS", "AS-ORG-08")]
    public async Task A_unit_is_deleted_over_HTTP_with_a_strategy_for_its_members()
    {
        var client = Client();
        var (unit, _) = await CreateAsync(client, OrgA, "Gone " + Guid.NewGuid().ToString("N")[..6]);
        var (target, _) = await CreateAsync(client, OrgA, "Heir " + Guid.NewGuid().ToString("N")[..6]);
        var user = Guid.CreateVersion7();
        _users.Known.Add((OrgA, user));
        await client.PostAsync(Url(OrgA, $"/{unit}/members"), Json($$"""{"userId":"{{user}}","role":"member"}"""));

        var blocked = await client.DeleteAsync(Url(OrgA, "/" + unit));
        var bad = await client.DeleteAsync(Url(OrgA, $"/{unit}?strategy=cascade"));
        var moved = await client.DeleteAsync(Url(OrgA, $"/{unit}?strategy=reassign&reassignTo={target}"));

        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal("unit.has_members", (await BodyAsync(blocked)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Url(OrgA, "/" + unit))).StatusCode);
        Assert.Equal(user, (await BodyAsync(await client.GetAsync(Url(OrgA, $"/{target}/members")))).GetProperty("items")[0].GetProperty("userId").GetGuid());

        _allow.Denied.Add("unit.delete");
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(Url(OrgA, "/" + target))).StatusCode);
        }
        finally
        {
            _allow.Denied.Clear();
        }

        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").DeleteAsync(Url(OrgA, "/" + target))).StatusCode);
    }

    private static string GroupsUrl(Guid org, string tail = "") => $"/admin/v1/organizations/{org}/groups{tail}";

    /// <summary>Sends one creating request twice with one key and returns both answers.</summary>
    private static async Task<(JsonElement First, JsonElement Second)> TwiceAsync(HttpClient client, string url, string body)
    {
        var key = Guid.NewGuid().ToString();
        async Task<HttpResponseMessage> SendAsync() => await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, url) { Content = Json(body), Headers = { { "Idempotency-Key", key } } });
        var first = await SendAsync();
        var second = await SendAsync();
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        return (await BodyAsync(first), await BodyAsync(second));
    }

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("AS", "AS-API-04")]
    public async Task A_repeated_create_of_a_unit_group_member_or_invitation_gives_the_first_answer_and_changes_nothing()
    {
        var client = Client();
        var name = "Once " + Guid.NewGuid().ToString("N")[..6];
        var user = Guid.CreateVersion7();
        _users.Known.Add((OrgA, user));

        var unit = await TwiceAsync(client, Url(OrgA), JsonSerializer.Serialize(new { name }));
        var unitId = unit.First.GetProperty("id").GetGuid();
        Assert.Equal(unit.First.GetRawText(), unit.Second.GetRawText());

        var group = await TwiceAsync(client, GroupsUrl(OrgA), JsonSerializer.Serialize(new { name }));
        var groupId = group.First.GetProperty("id").GetGuid();
        Assert.Equal(group.First.GetRawText(), group.Second.GetRawText());

        // Without the key the second answer would be 200: the member is there already.
        var member = await TwiceAsync(client, Url(OrgA, $"/{unitId}/members"), $$"""{"userId":"{{user}}","role":"member"}""");
        Assert.Equal(member.First.GetRawText(), member.Second.GetRawText());
        var groupMember = await TwiceAsync(client, GroupsUrl(OrgA, $"/{groupId}/members"), $$"""{"userId":"{{user}}"}""");
        Assert.Equal(groupMember.First.GetRawText(), groupMember.Second.GetRawText());

        // Without the key the second request would be 409 unit.invitation_recent.
        var queued = _mail.Queued;
        var invitation = await TwiceAsync(client, Url(OrgA, $"/{unitId}/invitations"), """{"email":"once@example.com","role":"member"}""");
        Assert.Equal(invitation.First.GetRawText(), invitation.Second.GetRawText());
        Assert.Equal(queued + 1, _mail.Queued);
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    [Trait("AS", "AS-ORG-05")]
    public async Task Groups_are_created_read_patched_with_an_etag_and_deleted_over_HTTP()
    {
        var client = Client();
        var name = "Eng " + Guid.NewGuid().ToString("N")[..6];
        var created = await client.PostAsync(GroupsUrl(OrgA), Json(JsonSerializer.Serialize(new { name })));
        var group = (await BodyAsync(created)).GetProperty("id").GetGuid();
        var child = await client.PostAsync(GroupsUrl(OrgA), Json(JsonSerializer.Serialize(new { name = "Sub", parentId = group })));
        var childId = (await BodyAsync(child)).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal($"{GroupsUrl(OrgA)}/{group}", created.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Created, child.StatusCode);
        var read = await client.GetAsync(GroupsUrl(OrgA, "/" + childId));
        Assert.Equal(2, (await BodyAsync(read)).GetProperty("depth").GetInt32());
        var tag = read.Headers.ETag!.Tag;

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Patch, GroupsUrl(OrgA, "/" + childId)) { Content = Json("""{"name":"x"}""") })).StatusCode); // no If-Match
        var cycle = await client.SendAsync(new HttpRequestMessage(HttpMethod.Patch, GroupsUrl(OrgA, "/" + group)) { Content = Json($$"""{"parentId":"{{childId}}"}"""), Headers = { { "If-Match", "\"1\"" } } });
        Assert.Equal(HttpStatusCode.Conflict, cycle.StatusCode);
        var renamed = await client.SendAsync(new HttpRequestMessage(HttpMethod.Patch, GroupsUrl(OrgA, "/" + childId)) { Content = Json("""{"name":"Renamed"}"""), Headers = { { "If-Match", tag } } });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.NotEqual(tag, renamed.Headers.ETag!.Tag);

        var listed = await BodyAsync(await client.GetAsync(GroupsUrl(OrgA)));
        Assert.Contains(listed.GetProperty("items").EnumerateArray(), g => g.GetProperty("id").GetGuid() == childId);

        var user = Guid.CreateVersion7();
        _users.Known.Add((OrgA, user));
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync(GroupsUrl(OrgA, $"/{childId}/members"), Json($$"""{"userId":"{{user}}"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(GroupsUrl(OrgA, $"/{childId}/members"), Json($$"""{"userId":"{{user}}"}"""))).StatusCode);
        var members = await BodyAsync(await client.GetAsync(GroupsUrl(OrgA, $"/{childId}/members")));
        Assert.Equal(user, members.GetProperty("items")[0].GetProperty("userId").GetGuid());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(GroupsUrl(OrgA, $"/{childId}/members?userId={user}"))).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(GroupsUrl(OrgA, "/" + group))).StatusCode);   // a group is inside it
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(GroupsUrl(OrgA, "/" + childId))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(GroupsUrl(OrgA, "/" + group))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(GroupsUrl(OrgA, "/" + group))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-ORG-003")]
    public async Task Groups_of_one_organization_are_not_seen_or_changed_from_another_and_need_their_permissions()
    {
        var client = Client();
        var created = await client.PostAsync(GroupsUrl(OrgA), Json(JsonSerializer.Serialize(new { name = "Secret " + Guid.NewGuid().ToString("N")[..6] })));
        var group = (await BodyAsync(created)).GetProperty("id").GetGuid();
        var b = Client("b");

        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(GroupsUrl(OrgA, "/" + group))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(GroupsUrl(OrgB, "/" + group))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync(GroupsUrl(OrgB, "/" + group))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync(GroupsUrl(OrgA), Json("""{"name":"Into A"}"""))).StatusCode);

        _allow.Denied.Add("group.read");
        _allow.Denied.Add("group.delete");
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(GroupsUrl(OrgA))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(GroupsUrl(OrgA, "/" + group))).StatusCode);
        }
        finally
        {
            _allow.Denied.Clear();
        }
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task The_roles_of_a_group_are_read_and_replaced_with_an_etag_over_HTTP()
    {
        var client = Client();
        var created = await client.PostAsync(GroupsUrl(OrgA), Json(JsonSerializer.Serialize(new { name = "Roles " + Guid.NewGuid().ToString("N")[..6] })));
        var url = GroupsUrl(OrgA, $"/{(await BodyAsync(created)).GetProperty("id").GetGuid()}/role-assignments");
        async Task<HttpResponseMessage> PutAsync(string body, string? etag)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = Json(body) };
            if (etag is not null)
            {
                request.Headers.Add("If-Match", etag);
            }

            return await client.SendAsync(request);
        }

        var empty = await client.GetAsync(url);
        var tag = empty.Headers.ETag!.Tag;

        Assert.Equal(0, (await BodyAsync(empty)).GetProperty("ids").GetArrayLength());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PutAsync("""{"ids":["auditor"]}""", null)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PutAsync("""{}""", tag)).StatusCode);
        var replaced = await PutAsync("""{"ids":["security-admin","auditor","auditor"]}""", tag);
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(["auditor", "security-admin"], (await BodyAsync(replaced)).GetProperty("ids").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal((await client.GetAsync(url)).Headers.ETag!.Tag, replaced.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PutAsync("""{"ids":[]}""", tag)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").GetAsync(url)).StatusCode);
    }
}
