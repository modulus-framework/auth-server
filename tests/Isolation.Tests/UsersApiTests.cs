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
using Synvro.Modules.MfaTotp.Api;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.UsersCredentials.Api;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The admin HTTP API of modules 004 and 010 on a real database (FR-USR-001, FR-MFA-004): isolation by organization, suspension, and the MFA reset.</summary>
[Collection("postgres")]
public sealed partial class UsersApiTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private readonly TestPasswordPolicy _passwords = new();
    private readonly TestBreachedPasswords _breached = new();

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier
    {
        public HashSet<string> Denied { get; } = [];

        public bool SteppedUp { get; set; } = true;

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(!Denied.Contains(permission));

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(SteppedUp);
    }

    private readonly Allow _access = new();

    private readonly EndedAccess _ended = new();

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-users-api";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddLogging();
                    s.AddRouting();
                    s.AddSynvroCommands();
                    s.AddSynvroPersistence(pg.AppConnectionString);
                    s.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationPasswordPolicy>(_passwords);
                    s.AddSingleton<Synvro.Modules.UsersCredentials.Application.IBreachedPasswords>(_breached);
                    s.AddSingleton<Synvro.Modules.Authorization.Contracts.IOrganizationOwnerDirectory, NoOwners>();
                    s.AddMfaTotpModule(new MfaSecretKeyOptions(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 3)).ToArray())));
                    var allow = _access;
                    s.AddSingleton<Synvro.Modules.Sessions.Contracts.ISessionService>(_ended);
                    s.AddSingleton<Synvro.Modules.Protocol.Contracts.IUserTokenRevoker>(_ended);
                    s.AddSingleton<IPermissionAuthorizer>(allow);
                    s.AddSingleton<IStepUpVerifier>(allow);
                    s.AddSingleton<ICurrentActor, Admin>();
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
                    app.UseEndpoints(e =>
                    {
                        e.MapUsersApi();
                        e.MapMfaAdminApi();
                    });
                }))
            .StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient Client(string organization) => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    private async Task<Guid> SeedUserAsync(Guid org, string username)
    {
        var id = Guid.CreateVersion7();
        await using var c = await pg.Migrator.OpenConnectionAsync();
        foreach (var (sql, ps) in new (string, (string, object)[])[]
        {
            ("INSERT INTO users.users (id, organization_id, username, status, display_name) VALUES (@id, @org, @u, 'Active', 'Ada')", [("id", id), ("org", org), ("u", username)]),
            ("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@e, @org, @id, @m, @m, true, now())", [("e", Guid.CreateVersion7()), ("org", org), ("id", id), ("m", $"{username}@mail.example")]),
        })
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
            await cmd.ExecuteNonQueryAsync();
        }

        return id;
    }

    private static string Url(Guid org, string tail = "") => $"/admin/v1/organizations/{org}/users{tail}";

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-16")]
    [Trait("Category", "Isolation")]
    public async Task Users_are_read_and_suspended_only_inside_their_own_organization()
    {
        var user = await SeedUserAsync(OrgA, $"ada-{Guid.NewGuid():N}");
        var a = Client("a");

        var read = await JsonAsync(await a.GetAsync(Url(OrgA, $"/{user}")));
        Assert.Equal("Active", read.GetProperty("status").GetString());
        Assert.EndsWith("@mail.example", read.GetProperty("email").GetString(), StringComparison.Ordinal);
        Assert.True(read.GetProperty("emailVerified").GetBoolean());
        Assert.DoesNotContain("hash", read.ToString(), StringComparison.OrdinalIgnoreCase);

        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var page = await JsonAsync(await a.GetAsync(Url(OrgA) + "?limit=1" + (cursor is null ? string.Empty : "&cursor=" + cursor)));
            ids.Add(page.GetProperty("items")[0].GetProperty("id").GetString()!);
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);
        Assert.Contains(user.ToString(), ids);

        // Another organization cannot read, list or suspend this user, by route or by host.
        var b = Client("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await b.GetAsync(Url(OrgA, $"/{user}"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await b.GetAsync(Url(OrgB, $"/{user}"))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await b.PostAsJsonAsync(Url(OrgB, $"/{user}:suspend"), new { reason = "test" })).StatusCode);

        Assert.Equal(System.Net.HttpStatusCode.OK, (await a.PostAsJsonAsync(Url(OrgA, $"/{user}:suspend"), new { reason = "test" })).StatusCode);
        Assert.Equal("Suspended", (await JsonAsync(await a.GetAsync(Url(OrgA, $"/{user}")))).GetProperty("status").GetString());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await a.PostAsJsonAsync(Url(OrgA, $"/{user}:suspend"), new { reason = "test" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await a.PostAsJsonAsync(Url(OrgA, $"/{user}:activate"), new { reason = "test" })).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-34")]
    public async Task An_initial_password_with_the_organizations_name_creates_no_user()
    {
        var a = Client("a");
        var name = $"org-{Guid.NewGuid():N}";
        _passwords.Names = ["acme-bank"];

        var refused = await a.PostAsJsonAsync(Url(OrgA), new { username = name, initialPassword = "welcome to acme-bank, nine" });
        var accepted = await a.PostAsJsonAsync(Url(OrgA), new { username = name, initialPassword = "correct horse battery 9" });

        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal("user.password_contains_organization_name", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(System.Net.HttpStatusCode.Created, accepted.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-23")]
    public async Task An_initial_password_must_meet_the_organizations_minimum_length()
    {
        var a = Client("a");
        var name = $"min-{Guid.NewGuid():N}";
        _passwords.Minimum = 30;

        var refused = await a.PostAsJsonAsync(Url(OrgA), new { username = name, initialPassword = "correct horse battery 9" });
        var accepted = await a.PostAsJsonAsync(Url(OrgA), new { username = name, initialPassword = "correct horse battery staple, nine" });

        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal("user.password_too_short", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(System.Net.HttpStatusCode.Created, accepted.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-30")]
    [Trait("AS", "AS-USR-31")]
    public async Task An_initial_password_that_is_breached_or_cannot_be_checked_creates_no_user()
    {
        var a = Client("a");
        var name = $"bre-{Guid.NewGuid():N}";
        _breached.Listed.Add("correct horse battery 9");

        var listed = await a.PostAsJsonAsync(Url(OrgA), new { username = name, initialPassword = "correct horse battery 9" });
        _breached.Unavailable = true;
        var unchecked_ = await a.PostAsJsonAsync(Url(OrgA), new { username = name, initialPassword = "correct horse battery 10" });
        // Without a password there is nothing to check.
        var invitedLater = await a.PostAsJsonAsync(Url(OrgA), new { username = name + "-np" });
        _breached.Unavailable = false;
        var accepted = await a.PostAsJsonAsync(Url(OrgA), new { username = name, initialPassword = "correct horse battery 10" });

        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, listed.StatusCode);
        Assert.Equal("user.password_breached", (await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, unchecked_.StatusCode);
        Assert.Equal("user.password_check_unavailable", (await unchecked_.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(System.Net.HttpStatusCode.Created, invitedLater.StatusCode);
        // Neither refusal left a user behind: the name is still free.
        Assert.Equal(System.Net.HttpStatusCode.Created, accepted.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-06")]
    public async Task An_administrator_creates_users_with_or_without_a_password_inside_their_organization()
    {
        var a = Client("a");
        var name = $"grace-{Guid.NewGuid():N}";
        var password = "correct horse battery 9";

        var created = await a.PostAsJsonAsync(Url(OrgA), new { username = name, email = $"{name}@mail.example", displayName = "Grace", initialPassword = password });
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        var text = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain(password, text, StringComparison.Ordinal);
        var user = JsonDocument.Parse(text).RootElement;
        Assert.Equal("Active", user.GetProperty("status").GetString());
        Assert.False(user.GetProperty("emailVerified").GetBoolean());
        var id = user.GetProperty("id").GetGuid();
        Assert.Equal(Url(OrgA, $"/{id}"), created.Headers.Location!.ToString());
        Assert.Equal("Active", (await JsonAsync(await a.GetAsync(Url(OrgA, $"/{id}")))).GetProperty("status").GetString());

        // Without a password the user waits as Pending.
        var other = $"{name}-2";
        var pending = await JsonAsync(await a.PostAsJsonAsync(Url(OrgA), new { username = other, email = $"{other}@mail.example" }));
        Assert.Equal("Pending", pending.GetProperty("status").GetString());

        // A taken username is a conflict (email uniqueness applies to verified emails only, AS-USR-05). Weak passwords and bad input are refused; another organization cannot create here.
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await a.PostAsJsonAsync(Url(OrgA), new { username = name, email = $"x-{name}@mail.example" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.PostAsJsonAsync(Url(OrgA), new { username = $"z-{name}", email = $"z-{name}@mail.example", initialPassword = "short" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.PostAsJsonAsync(Url(OrgA), new { username = "has space", email = "s@mail.example" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.PostAsJsonAsync(Url(OrgA), new { username = $"w-{name}", email = "not-an-email" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("b").PostAsJsonAsync(Url(OrgA), new { username = "q", email = "q@mail.example" })).StatusCode);

        // The same username may exist in another organization (AS-USR-05).
        Assert.Equal(System.Net.HttpStatusCode.Created, (await Client("b").PostAsJsonAsync(Url(OrgB), new { username = name, email = $"{name}@mail.example" })).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-05")]
    public async Task A_user_may_have_no_email_and_carries_a_locale_and_validated_attributes()
    {
        var a = Client("a");
        var name = $"nomail-{Guid.NewGuid():N}";
        var created = await a.PostAsJsonAsync(Url(OrgA), new { username = name, locale = "pt-BR", attributes = new { department = "ops", level = 3, contractor = true } });
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        var id = (await JsonAsync(created)).GetProperty("id").GetGuid();

        var read = await JsonAsync(await a.GetAsync(Url(OrgA, $"/{id}")));
        Assert.Equal(JsonValueKind.Null, read.GetProperty("email").ValueKind);
        Assert.Equal("pt-BR", read.GetProperty("locale").GetString());
        Assert.Equal("ops", read.GetProperty("attributes").GetProperty("department").GetString());
        Assert.Equal(3, read.GetProperty("attributes").GetProperty("level").GetInt32());

        // Bad locale, bad keys, nested values and too many attributes are refused.
        async Task<System.Net.HttpStatusCode> TryAsync(object body) => (await a.PostAsJsonAsync(Url(OrgA), body)).StatusCode;
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, await TryAsync(new { username = $"l-{name}", locale = "not a locale" }));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, await TryAsync(new { username = $"k-{name}", attributes = new Dictionary<string, object> { ["Bad Key"] = "x" } }));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, await TryAsync(new { username = $"n-{name}", attributes = new { nested = new { a = 1 } } }));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, await TryAsync(new { username = $"m-{name}", attributes = Enumerable.Range(0, 51).ToDictionary(i => $"k{i}", _ => (object)"v") }));
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-02")]
    public async Task A_user_profile_is_patched_with_optimistic_concurrency_inside_the_own_organization()
    {
        var a = Client("a");
        var user = await SeedUserAsync(OrgA, $"patch-{Guid.NewGuid():N}");
        static HttpRequestMessage Patch(Guid org, Guid id, object body, string? etag)
        {
            var request = new HttpRequestMessage(HttpMethod.Patch, Url(org, $"/{id}")) { Content = JsonContent.Create(body) };
            if (etag is not null) { request.Headers.TryAddWithoutValidation("If-Match", etag); }
            return request;
        }

        var read = await a.GetAsync(Url(OrgA, $"/{user}"));
        var etag = read.Headers.ETag!.Tag;

        // Merge: set fields and attributes; the response carries the new ETag.
        var first = await a.SendAsync(Patch(OrgA, user, new { displayName = "Ada L.", locale = "de", timezone = "Europe/Berlin", attributes = new { team = "a", level = 1 } }, etag));
        Assert.Equal(System.Net.HttpStatusCode.OK, first.StatusCode);
        var next = first.Headers.ETag!.Tag;
        Assert.NotEqual(etag, next);
        var body = await JsonAsync(first);
        Assert.Equal("Ada L.", body.GetProperty("displayName").GetString());
        Assert.Equal("Europe/Berlin", body.GetProperty("timezone").GetString());

        // A stale ETag is a conflict and changes nothing; a missing one is refused.
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await a.SendAsync(Patch(OrgA, user, new { displayName = "Stale" }, etag))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.SendAsync(Patch(OrgA, user, new { displayName = "NoTag" }, null))).StatusCode);

        // A null attribute removes the key, an empty string clears a field; other attributes stay.
        var second = await JsonAsync(await a.SendAsync(Patch(OrgA, user, new { locale = "", attributes = new Dictionary<string, object?> { ["team"] = null } }, next)));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("locale").ValueKind);
        Assert.False(second.GetProperty("attributes").TryGetProperty("team", out _));
        Assert.Equal(1, second.GetProperty("attributes").GetProperty("level").GetInt32());

        // Email and phone, bad values and suspended-then-edit rules.
        var current = (await a.GetAsync(Url(OrgA, $"/{user}"))).Headers.ETag!.Tag;
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.SendAsync(Patch(OrgA, user, new { email = "new@mail.example" }, current))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.SendAsync(Patch(OrgA, user, new { timezone = "Mars/Base" }, current))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.SendAsync(Patch(OrgA, user, new { locale = "not a locale" }, current))).StatusCode);

        // Suspending bumps the version, so an old ETag no longer applies.
        Assert.Equal(System.Net.HttpStatusCode.OK, (await a.PostAsJsonAsync(Url(OrgA, $"/{user}:suspend"), new { reason = "test" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await a.SendAsync(Patch(OrgA, user, new { displayName = "Late" }, current))).StatusCode);

        // Another organization cannot patch this user.
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("b").SendAsync(Patch(OrgA, user, new { displayName = "x" }, current))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("b").SendAsync(Patch(OrgB, user, new { displayName = "x" }, current))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-09")]
    public async Task Lifecycle_transitions_need_a_reason_follow_the_state_machine_and_unlock_clears_a_lockout()
    {
        var a = Client("a");
        var user = await SeedUserAsync(OrgA, $"life-{Guid.NewGuid():N}");
        async Task<HttpResponseMessage> PostAsync(string verb, object? body = null) => await a.PostAsJsonAsync(Url(OrgA, $"/{user}:{verb}"), body ?? new { reason = "audit ticket 17" });
        async Task<string> StatusAsync() => (await JsonAsync(await a.GetAsync(Url(OrgA, $"/{user}")))).GetProperty("status").GetString()!;

        // A reason is required, and no transition happens without it.
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PostAsync("deactivate", new { reason = " " })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await a.PostAsync(Url(OrgA, $"/{user}:deactivate"), null)).StatusCode);
        Assert.Equal("Active", await StatusAsync());

        Assert.Equal(System.Net.HttpStatusCode.OK, (await PostAsync("deactivate")).StatusCode);
        Assert.Equal("Inactive", await StatusAsync());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostAsync("deactivate")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await PostAsync("activate")).StatusCode);

        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostAsync("restore")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await PostAsync("archive")).StatusCode);
        Assert.Equal("Archived", await StatusAsync());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostAsync("archive")).StatusCode);
        // An archived user is not editable even with the current ETag.
        var etag = (await a.GetAsync(Url(OrgA, $"/{user}"))).Headers.ETag!.Tag;
        var edit = new HttpRequestMessage(HttpMethod.Patch, Url(OrgA, $"/{user}")) { Content = JsonContent.Create(new { displayName = "x" }) };
        edit.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await a.SendAsync(edit)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await PostAsync("restore")).StatusCode);
        Assert.Equal("Inactive", await StatusAsync());

        // Unlock: only a locked user, and it clears the lock and the counter.
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostAsync("unlock")).StatusCode);
        await using (var c = await pg.Migrator.OpenConnectionAsync())
        {
            await using var cmd = new NpgsqlCommand("UPDATE users.users SET locked_until = now() + interval '1 hour' WHERE id = @id", c);
            cmd.Parameters.AddWithValue("id", user);
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.Equal(System.Net.HttpStatusCode.OK, (await PostAsync("unlock")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostAsync("unlock")).StatusCode);

        // Another organization cannot move this user.
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("b").PostAsJsonAsync(Url(OrgB, $"/{user}:archive"), new { reason = "x" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("b").PostAsJsonAsync(Url(OrgA, $"/{user}:archive"), new { reason = "x" })).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-MFA-004")]
    [Trait("AS", "AS-MFA-05")]
    public async Task An_administrator_resets_the_mfa_of_a_user_of_their_own_organization_only()
    {
        var user = Guid.CreateVersion7();
        var mfa = _host.Services.GetRequiredService<IMfaService>();
        Assert.NotNull(await mfa.BeginTotpEnrollmentAsync(OrgA, user, "Acme", "ada", default));

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("b").PostAsync(Url(OrgB, $"/{user}/mfa:reset"), null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await Client("a").PostAsync(Url(OrgA, $"/{user}/mfa:reset"), null)).StatusCode);
        Assert.False(await mfa.HasActiveTotpAsync(OrgA, user, default));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").PostAsync(Url(OrgA, $"/{user}/mfa:reset"), null)).StatusCode);
    }
}
