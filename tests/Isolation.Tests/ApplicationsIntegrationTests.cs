using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Api;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Modules 008 and 007 together on a real database and HTTP: an application created by command authenticates at the token endpoint of its own organization only (FR-APP-001/002, FR-OID-002).</summary>
[Collection("postgres")]
public sealed partial class ApplicationsIntegrationTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-apps";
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
                    s.AddApplicationsModule(new ClientSecretPepperOptions(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 7)).ToArray())));
                    s.AddProtocolModule(new ProtocolOptions(RequireHttps: false));
                    s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                    var allow = new Allow();
                    s.AddSingleton<IPermissionAuthorizer>(allow);
                    s.AddSingleton<IStepUpVerifier>(allow);
                    s.AddSingleton<ICurrentActor, Admin>();
                    s.AddSingleton<ICorrelationContext, Correlation>();
                    s.AddSingleton<IClock, UtcClock>();
                })
                .Configure(app =>
                {
                    // Stand-in for module 001's resolution: organization from the request host.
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
                    app.UseEndpoints(e => e.MapApplicationsApi());
                    app.UseProtocol();
                }))
            .StartAsync();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private async Task<Result<T>> SendAsync<T>(Guid org, ICommand<T> command)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), "x", new Uri("https://x.auth.localhost/")));
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    private async Task<HttpResponseMessage> TokenAsync(string organization, string clientId, string secret, string? scope = null)
    {
        var client = _host.GetTestClient();
        client.BaseAddress = new Uri($"https://{organization}.auth.localhost");
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret };
        if (scope is not null) { form["scope"] = scope; }
        return await client.PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    private async Task<long> CountAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<CreatedApplicationDto> CreateM2mAsync(Guid org, params string[] scopes)
    {
        await RegisterScopesAsync(org, scopes);
        var created = await SendAsync(org, new CreateApplicationCommand("Orders service", "m2m", [], scopes, null, true, null));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return created.Value;
    }

    [Fact]
    [Trait("FR", "FR-APP-002")]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-APP-02")]
    public async Task A_created_application_gets_a_token_from_its_own_organization_and_only_a_hash_is_stored()
    {
        var created = await CreateM2mAsync(OrgA, "orders.read");

        var response = await TokenAsync("a", created.Application.ClientId, created.ClientSecret!, "orders.read");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);

        var token = JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
        var client = _host.GetTestClient();
        client.BaseAddress = new Uri("https://a.auth.localhost");
        var jwks = new JsonWebKeySet(await (await client.GetAsync("/connect/jwks")).Content.ReadAsStringAsync());
        var valid = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters { ValidIssuer = "https://a.auth.localhost/", IssuerSigningKeys = jwks.GetSigningKeys(), ValidateAudience = false });
        Assert.True(valid.IsValid, valid.Exception?.Message);
        Assert.Equal(created.Application.ClientId, ((JsonWebToken)valid.SecurityToken).Subject);

        Assert.Equal(0, await CountAsync("SELECT count(*) FROM apps.applications WHERE settings_jsonb::text LIKE '%' || @s || '%' OR name LIKE '%' || @s || '%'", ("s", created.ClientSecret!)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM apps.application_credentials WHERE application_id = @a AND length(secret_hash) = 32 AND encode(secret_hash, 'escape') <> @s", ("a", created.Application.Id), ("s", created.ClientSecret!)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'application.created' AND payload::text LIKE '%' || @a || '%'", ("o", OrgA), ("a", created.Application.Id.ToString())));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE payload::text LIKE '%' || @s || '%'", ("s", created.ClientSecret!)));
    }

    // The record kept to replay a create must not keep the secret that is shown once.
    [Fact]
    [Trait("FR", "FR-AUD-006")]
    [Trait("AS", "AS-AUD-08")]
    public async Task A_repeated_create_returns_the_same_application_and_the_secret_is_not_kept()
    {
        var command = new CreateApplicationCommand("Replayed", "m2m", [], ["orders.read"], null, true, "replay-" + Guid.NewGuid().ToString("N"));

        var first = await SendAsync(OrgA, command);
        var second = await SendAsync(OrgA, command);

        Assert.NotNull(first.Value.ClientSecret);
        Assert.Equal(first.Value.Application.Id, second.Value.Application.Id);
        Assert.Null(second.Value.ClientSecret);
    }

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("FR", "FR-AUD-006")]
    [Trait("AS", "AS-API-04")]
    public async Task A_repeated_new_secret_or_resource_gives_the_first_answer_without_the_secret_and_makes_nothing_more()
    {
        var created = await CreateM2mAsync(OrgA, "orders.read");
        var client = _host.GetTestClient();
        client.BaseAddress = new Uri("https://a.auth.localhost");
        async Task<HttpResponseMessage> PostAsync(string url, object body, string key) =>
            await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body), Headers = { { "Idempotency-Key", key } } });
        var credentials = $"/admin/v1/organizations/{OrgA}/applications/{created.Application.Id}/credentials";

        var key = Guid.NewGuid().ToString();
        var first = JsonDocument.Parse(await (await PostAsync(credentials, new { overlapHours = 24 }, key)).Content.ReadAsStringAsync()).RootElement;
        var second = await PostAsync(credentials, new { overlapHours = 24 }, key);
        var repeated = JsonDocument.Parse(await second.Content.ReadAsStringAsync()).RootElement;

        var secret = first.GetProperty("secret").GetString()!;
        Assert.Equal(System.Net.HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(first.GetProperty("id").GetGuid(), repeated.GetProperty("id").GetGuid());
        Assert.False(repeated.TryGetProperty("secret", out _));
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM apps.application_credentials WHERE application_id = @a", ("a", created.Application.Id)));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM core.idempotency_keys WHERE response::text LIKE '%' || @s || '%'", ("s", secret)));

        var resources = $"/admin/v1/organizations/{OrgA}/resources";
        var resource = new { identifier = "https://api.example/" + Guid.NewGuid().ToString("N"), name = "Once", scopes = Array.Empty<string>() };
        key = Guid.NewGuid().ToString();
        var made = await PostAsync(resources, resource, key);
        var again = await PostAsync(resources, resource, key);

        Assert.Equal(System.Net.HttpStatusCode.Created, made.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Created, again.StatusCode);
        Assert.Equal(made.Headers.ETag, again.Headers.ETag);
        Assert.Equal(await made.Content.ReadAsStringAsync(), await again.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("FR", "FR-AUD-006")]
    public async Task The_migration_removes_secrets_that_were_already_kept()
    {
        var key = "stored-" + Guid.NewGuid().ToString("N");
        await CountAsync("WITH i AS (INSERT INTO core.idempotency_keys (organization_id, key, request_hash, response_type, response) VALUES (@o, @k, 'h', 't', '{\"clientSecret\":\"left-over\",\"application\":{}}') RETURNING 1) SELECT count(*) FROM i", ("o", OrgA), ("k", key));

        var assembly = typeof(NpgsqlUnitOfWork).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("0005_no_secrets_in_idempotency.sql", StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        await using (var migration = pg.Migrator.CreateCommand(await reader.ReadToEndAsync()))
        {
            await migration.ExecuteNonQueryAsync();
        }

        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.idempotency_keys WHERE key = @k AND response -> 'clientSecret' = 'null'::jsonb", ("k", key)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'core' AND relname = 'idempotency_keys' AND relforcerowsecurity"));
    }

    // BR / BRS-v1.1 A-03: the client of organization A does not exist in B.
    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("FR", "FR-OID-002")]
    public async Task The_client_of_one_organization_cannot_authenticate_at_another()
    {
        var created = await CreateM2mAsync(OrgA, "orders.read");

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await TokenAsync("b", created.Application.ClientId, created.ClientSecret!)).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-APP-002")]
    [Trait("FR", "FR-OID-002")]
    public async Task A_scope_the_application_is_not_allowed_is_refused_at_the_token_endpoint()
    {
        var created = await CreateM2mAsync(OrgA, "orders.read");

        var response = await TokenAsync("a", created.Application.ClientId, created.ClientSecret!, "orders.write");

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    // AS-APP-03 (overlap) and BR-010 on the real stack.
    [Fact]
    [Trait("FR", "FR-APP-002")]
    [Trait("AS", "AS-APP-03")]
    public async Task Rotation_keeps_the_old_secret_during_the_overlap_and_revokes_it_without_one()
    {
        var created = await CreateM2mAsync(OrgA, "orders.read");
        var id = created.Application.Id;

        var rotated = await SendAsync(OrgA, new RotateClientSecretCommand(id, 24));
        Assert.True(rotated.IsSuccess, rotated.IsFailure ? rotated.Error.Code : null);
        Assert.True((await TokenAsync("a", created.Application.ClientId, created.ClientSecret!)).IsSuccessStatusCode);
        Assert.True((await TokenAsync("a", created.Application.ClientId, rotated.Value.ClientSecret)).IsSuccessStatusCode);

        var hard = await SendAsync(OrgA, new RotateClientSecretCommand(id, 0));
        Assert.True(hard.IsSuccess);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await TokenAsync("a", created.Application.ClientId, created.ClientSecret!)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await TokenAsync("a", created.Application.ClientId, rotated.Value.ClientSecret)).StatusCode);
        Assert.True((await TokenAsync("a", created.Application.ClientId, hard.Value.ClientSecret)).IsSuccessStatusCode);
    }

    // BR-011 on the real stack.
    [Fact]
    [Trait("FR", "FR-APP-001")]
    public async Task A_disabled_application_is_refused_and_works_again_when_reactivated()
    {
        var created = await CreateM2mAsync(OrgA, "orders.read");

        Assert.True((await SendAsync(OrgA, new SetApplicationStatusCommand(created.Application.Id, false))).IsSuccess);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await TokenAsync("a", created.Application.ClientId, created.ClientSecret!)).StatusCode);

        Assert.True((await SendAsync(OrgA, new SetApplicationStatusCommand(created.Application.Id, true))).IsSuccess);
        Assert.True((await TokenAsync("a", created.Application.ClientId, created.ClientSecret!)).IsSuccessStatusCode);
    }

    // Constitution I on the apps schema.
    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("Category", "Isolation")]
    public async Task Applications_of_another_organization_are_invisible_and_cannot_be_changed()
    {
        var created = await CreateM2mAsync(OrgA, "orders.read");

        var other = await SendAsync(OrgB, new SetApplicationStatusCommand(created.Application.Id, false));
        Assert.Equal(ErrorKind.NotFound, other.Error.Kind);
        Assert.Equal(ErrorKind.NotFound, (await SendAsync(OrgB, new RotateClientSecretCommand(created.Application.Id, 0))).Error.Kind);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM apps.applications WHERE id = @a AND status = 'Active'", ("a", created.Application.Id)));
    }

    // AS-APP-12 on the real database.
    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-12")]
    [Trait("Category", "Isolation")]
    public async Task The_same_client_id_is_allowed_in_two_organizations_but_not_twice_in_one()
    {
        const string Sql = "INSERT INTO apps.applications (id, organization_id, client_id, name, type, status, grant_types) VALUES (@id, @org, 'shared-id', 'x', 'm2m', 'Active', ARRAY['client_credentials'])";
        async Task InsertAsync(Guid org)
        {
            await using var c = await pg.Migrator.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand(Sql, c);
            cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
            cmd.Parameters.AddWithValue("org", org);
            await cmd.ExecuteNonQueryAsync();
        }

        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        await InsertAsync(a);
        await InsertAsync(b);
        await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(a));
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    public async Task Redirect_uris_and_scopes_are_stored_for_a_web_application()
    {
        var created = await SendAsync(OrgA, new CreateApplicationCommand("Portal", "web", ["https://portal.example.com/cb"], ["openid", "profile"], null, true, null));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        var id = created.Value.Application.Id;

        Assert.Equal(1, await CountAsync("SELECT count(*) FROM apps.redirect_uris WHERE application_id = @a AND uri = 'https://portal.example.com/cb'", ("a", id)));
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM apps.application_scopes WHERE application_id = @a", ("a", id)));
    }

    private HttpClient ApiClient(string organization) => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    // FR-APP-001/002, AS-APP-02: the admin API shows the secret once, never in reads, and only inside the route's own organization.
    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("FR", "FR-APP-002")]
    [Trait("AS", "AS-APP-02")]
    public async Task The_admin_api_creates_lists_rotates_and_deactivates_applications_of_its_own_organization()
    {
        var client = ApiClient("a");
        var baseUrl = $"/admin/v1/organizations/{OrgA}/applications";

        var created = await client.PostAsJsonAsync(baseUrl, new { name = "Orders service", type = "m2m", scopes = (string[])["orders.read"] });
        var createdBody = await created.Content.ReadAsStringAsync();
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        var json = JsonDocument.Parse(createdBody).RootElement;
        var id = json.GetProperty("application").GetProperty("id").GetString()!;
        Assert.False(string.IsNullOrEmpty(json.GetProperty("clientSecret").GetString()));

        var read = await (await client.GetAsync($"{baseUrl}/{id}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret", read, StringComparison.OrdinalIgnoreCase);
        // Paging one at a time walks every application of the organization, and only of the organization.
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = JsonDocument.Parse(await (await client.GetAsync(baseUrl + "?limit=1" + (cursor is null ? string.Empty : "&cursor=" + cursor))).Content.ReadAsStringAsync()).RootElement;
            Assert.Single(page.GetProperty("items").EnumerateArray());
            seen.Add(page.GetProperty("items")[0].GetProperty("id").GetString()!);
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);
        Assert.Contains(id, seen);
        Assert.Equal(seen.Count, seen.Distinct().Count());

        var rotated = await client.PostAsJsonAsync($"{baseUrl}/{id}/credentials", new { overlapHours = 0 });
        Assert.Equal(System.Net.HttpStatusCode.Created, rotated.StatusCode);
        Assert.False(string.IsNullOrEmpty(JsonDocument.Parse(await rotated.Content.ReadAsStringAsync()).RootElement.GetProperty("secret").GetString()));

        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PostAsync($"{baseUrl}/{id}:deactivate", null)).StatusCode);
        Assert.Equal("Disabled", JsonDocument.Parse(await (await client.GetAsync($"{baseUrl}/{id}")).Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());

        // Another organization: the route of A on B's host is 404, and B's own route cannot see A's application.
        var other = ApiClient("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync($"{baseUrl}/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync($"/admin/v1/organizations/{OrgB}/applications/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PostAsync($"/admin/v1/organizations/{OrgB}/applications/{id}:deactivate", null)).StatusCode);

        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.GetAsync(baseUrl + "?cursor=%25%25")).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-30")]
    public async Task A_deleted_application_is_gone_from_the_api_and_its_client_id_stays_taken()
    {
        var client = ApiClient("a");
        var baseUrl = $"/admin/v1/organizations/{OrgA}/applications";
        var clientId = "gone-" + Guid.NewGuid().ToString("N")[..10];
        var created = await client.PostAsJsonAsync(baseUrl, new { name = "Gone", type = "m2m", clientId });
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("application").GetProperty("id").GetString()!;

        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.DeleteAsync($"{baseUrl}/{id}")).StatusCode); // still active
        await client.PostAsync($"{baseUrl}/{id}:deactivate", null);
        var other = ApiClient("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.DeleteAsync($"{baseUrl}/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.DeleteAsync($"/admin/v1/organizations/{OrgB}/applications/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await client.DeleteAsync($"{baseUrl}/{id}")).StatusCode);

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync($"{baseUrl}/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.PostAsync($"{baseUrl}/{id}:activate", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.DeleteAsync($"{baseUrl}/{id}")).StatusCode);
        Assert.DoesNotContain(id, await (await client.GetAsync(baseUrl + "?limit=200")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var again = await client.PostAsJsonAsync(baseUrl, new { name = "Again", type = "m2m", clientId });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    public async Task The_admin_api_replaces_cors_origins_only_with_canonical_origins_and_reads_them_back()
    {
        var client = ApiClient("a");
        var baseUrl = $"/admin/v1/organizations/{OrgA}/applications";
        var created = await client.PostAsJsonAsync(baseUrl, new { name = "Spa", type = "spa", redirectUris = (string[])["https://spa.example.com/cb"], allowedOrigins = (string[])["https://spa.example.com"] });
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("application").GetProperty("id").GetString()!;
        async Task<JsonElement> Read() => JsonDocument.Parse(await (await client.GetAsync($"{baseUrl}/{id}")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["https://spa.example.com"], (await Read()).GetProperty("allowedOrigins").EnumerateArray().Select(o => o.GetString()));

        var put = await client.PutAsJsonAsync($"{baseUrl}/{id}/origins", new { values = (string[])["https://spa.example.com", "https://admin.example.com", "http://localhost:5173"] });
        Assert.Equal(System.Net.HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(3, JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement.GetProperty("values").GetArrayLength());
        Assert.Equal(3, (await Read()).GetProperty("allowedOrigins").GetArrayLength());

        // A wildcard, a path, plain http, the default port, upper case and a missing body are refused and change nothing.
        foreach (var bad in new[] { "*", "https://*.example.com", "https://spa.example.com/", "https://spa.example.com/app", "http://spa.example.com", "https://spa.example.com:443", "HTTPS://SPA.EXAMPLE.COM" })
        {
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PutAsJsonAsync($"{baseUrl}/{id}/origins", new { values = (string[])["https://ok.example.com", bad] })).StatusCode);
        }

        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PutAsJsonAsync($"{baseUrl}/{id}/origins", new { })).StatusCode);
        Assert.Equal(3, (await Read()).GetProperty("allowedOrigins").GetArrayLength());
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(baseUrl, new { name = "Bad", type = "spa", redirectUris = (string[])["https://bad.example.com/cb"], allowedOrigins = (string[])["https://bad.example.com/"] })).StatusCode);

        // Another organization cannot change them; an unknown application is 404; the list may be emptied.
        var other = ApiClient("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"{baseUrl}/{id}/origins", new { values = (string[])["https://evil.example.com"] })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"/admin/v1/organizations/{OrgB}/applications/{id}/origins", new { values = (string[])["https://evil.example.com"] })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{baseUrl}/{Guid.NewGuid()}/origins", new { values = Array.Empty<string>() })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PutAsJsonAsync($"{baseUrl}/{id}/origins", new { values = Array.Empty<string>() })).StatusCode);
        Assert.Equal(0, (await Read()).GetProperty("allowedOrigins").GetArrayLength());

        // Whether an assignment is required is read back, so a screen can show it (FR-APP-004).
        Assert.False((await Read()).GetProperty("assignmentRequired").GetBoolean());
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PutAsJsonAsync($"{baseUrl}/{id}/assignment-policy", new { required = true })).StatusCode);
        Assert.True((await Read()).GetProperty("assignmentRequired").GetBoolean());
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    public async Task The_directory_allows_an_origin_only_for_an_active_application_of_the_same_organization()
    {
        var client = ApiClient("a");
        var baseUrl = $"/admin/v1/organizations/{OrgA}/applications";
        var origin = $"https://{Guid.NewGuid().ToString("N")[..10]}.example.com";
        var created = await client.PostAsJsonAsync(baseUrl, new { name = "Spa", type = "spa", redirectUris = (string[])["https://spa.example.com/cb"] });
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("application").GetProperty("id").GetString()!;
        var directory = _host.Services.GetRequiredService<Synvro.Modules.Protocol.Contracts.IProtocolClientDirectory>();

        Assert.False(await directory.IsOriginAllowedAsync(OrgA, origin, default)); // nobody lists it yet
        await client.PutAsJsonAsync($"{baseUrl}/{id}/origins", new { values = (string[])[origin] });

        Assert.True(await directory.IsOriginAllowedAsync(OrgA, origin, default));
        Assert.False(await directory.IsOriginAllowedAsync(OrgB, origin, default));                 // another organization's applications are not asked
        Assert.False(await directory.IsOriginAllowedAsync(OrgA, origin + ":8443", default));       // exact
        Assert.False(await directory.IsOriginAllowedAsync(OrgA, origin.ToUpperInvariant(), default));

        await client.PostAsync($"{baseUrl}/{id}:deactivate", null);
        Assert.False(await directory.IsOriginAllowedAsync(OrgA, origin, default));                 // a disabled application's origins do not count
        await client.PostAsync($"{baseUrl}/{id}:activate", null);
        Assert.True(await directory.IsOriginAllowedAsync(OrgA, origin, default));
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-04")]
    [Trait("AS", "AS-APP-18")]
    public async Task The_admin_api_replaces_redirect_and_post_logout_uris_under_the_same_rules_as_creation()
    {
        var client = ApiClient("a");
        var baseUrl = $"/admin/v1/organizations/{OrgA}/applications";
        var created = await client.PostAsJsonAsync(baseUrl, new { name = "Portal", type = "spa", redirectUris = (string[])["https://portal.example.com/cb"] });
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        Assert.False(JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.TryGetProperty("clientSecret", out var secret) && secret.ValueKind == JsonValueKind.String); // a public client has no secret
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("application").GetProperty("id").GetString()!;

        var put = await client.PutAsJsonAsync($"{baseUrl}/{id}/redirect-uris", new { values = (string[])["https://portal.example.com/cb", "https://portal.example.com/silent"] });
        Assert.Equal(System.Net.HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement.GetProperty("values").GetArrayLength());
        var read = JsonDocument.Parse(await (await client.GetAsync($"{baseUrl}/{id}")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, read.GetProperty("redirectUris").GetArrayLength());

        // Plain http, wildcards, an empty list for the code flow and a missing body are refused and change nothing.
        foreach (var bad in new[] { (string[])["http://portal.example.com/cb"], ["https://*.example.com/cb"], []})
        {
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PutAsJsonAsync($"{baseUrl}/{id}/redirect-uris", new { values = bad })).StatusCode);
        }

        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PutAsJsonAsync($"{baseUrl}/{id}/redirect-uris", new { })).StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await (await client.GetAsync($"{baseUrl}/{id}")).Content.ReadAsStringAsync()).RootElement.GetProperty("redirectUris").GetArrayLength());

        // Post-logout URIs follow the same rules and may be emptied.
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PutAsJsonAsync($"{baseUrl}/{id}/post-logout-uris", new { values = (string[])["https://portal.example.com/bye"] })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PutAsJsonAsync($"{baseUrl}/{id}/post-logout-uris", new { values = (string[])["https://*.example.com/bye"] })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PutAsJsonAsync($"{baseUrl}/{id}/post-logout-uris", new { values = Array.Empty<string>() })).StatusCode);

        // What was set can be read back, so that saving a form cannot undo what it could not show (AS-APP-18).
        async Task<JsonElement> Read() => JsonDocument.Parse(await (await client.GetAsync($"{baseUrl}/{id}")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(0, (await Read()).GetProperty("postLogoutUris").GetArrayLength());
        Assert.False((await Read()).GetProperty("backchannelLogoutSessionRequired").GetBoolean());
        await client.PutAsJsonAsync($"{baseUrl}/{id}/post-logout-uris", new { values = (string[])["https://portal.example.com/bye"] });
        await client.PutAsJsonAsync($"{baseUrl}/{id}/backchannel-logout", new { uri = "https://portal.example.com/bc", sessionRequired = true });
        Assert.Equal("https://portal.example.com/bye", (await Read()).GetProperty("postLogoutUris")[0].GetString());
        Assert.True((await Read()).GetProperty("backchannelLogoutSessionRequired").GetBoolean());
        var listed = JsonDocument.Parse(await (await client.GetAsync(baseUrl)).Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().Single(a => a.GetProperty("id").GetString() == id);
        Assert.Equal(1, listed.GetProperty("postLogoutUris").GetArrayLength());

        // Another organization cannot change them, by route or by host; an unknown application is 404.
        var other = ApiClient("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"{baseUrl}/{id}/redirect-uris", new { values = (string[])["https://evil.example.com/cb"] })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"/admin/v1/organizations/{OrgB}/applications/{id}/redirect-uris", new { values = (string[])["https://evil.example.com/cb"] })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{baseUrl}/{Guid.NewGuid()}/redirect-uris", new { values = (string[])["https://x.example.com/cb"] })).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-APP-002")]
    [Trait("AS", "AS-APP-02")]
    public async Task The_admin_api_lists_and_revokes_credentials_without_exposing_secrets()
    {
        var client = ApiClient("a");
        var baseUrl = $"/admin/v1/organizations/{OrgA}/applications";
        var created = JsonDocument.Parse(await (await client.PostAsJsonAsync(baseUrl, new { name = "Job", type = "m2m" })).Content.ReadAsStringAsync()).RootElement;
        var id = created.GetProperty("application").GetProperty("id").GetString()!;
        var clientId = created.GetProperty("application").GetProperty("clientId").GetString()!;
        var first = created.GetProperty("clientSecret").GetString()!;

        var rotated = JsonDocument.Parse(await (await client.PostAsJsonAsync($"{baseUrl}/{id}/credentials", new { overlapHours = 24 })).Content.ReadAsStringAsync()).RootElement;
        var secondId = rotated.GetProperty("id").GetString()!;
        var second = rotated.GetProperty("secret").GetString()!;
        Assert.NotEqual(Guid.Empty.ToString(), secondId);

        var listText = await (await client.GetAsync($"{baseUrl}/{id}/credentials")).Content.ReadAsStringAsync();
        var list = JsonDocument.Parse(listText).RootElement;
        Assert.Equal(2, list.GetArrayLength());
        Assert.DoesNotContain(first, listText, StringComparison.Ordinal);
        Assert.DoesNotContain(second, listText, StringComparison.Ordinal);
        Assert.DoesNotContain("secretHash", listText, StringComparison.OrdinalIgnoreCase);
        var firstId = list.EnumerateArray().Single(c => c.GetProperty("state").GetString() == "Expiring").GetProperty("id").GetString()!;

        // Both work during the overlap; revoking the old one ends it at once and leaves the new one.
        Assert.True((await TokenAsync("a", clientId, first)).IsSuccessStatusCode);
        var revoked = await client.PostAsync($"{baseUrl}/{id}/credentials/{firstId}:revoke", null);
        Assert.Equal(System.Net.HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal("Revoked", JsonDocument.Parse(await revoked.Content.ReadAsStringAsync()).RootElement.GetProperty("state").GetString());
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await TokenAsync("a", clientId, first)).StatusCode);
        Assert.True((await TokenAsync("a", clientId, second)).IsSuccessStatusCode);

        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsync($"{baseUrl}/{id}/credentials/{firstId}:revoke", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.PostAsync($"{baseUrl}/{id}/credentials/{Guid.CreateVersion7()}:revoke", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.PostAsync($"{baseUrl}/{Guid.CreateVersion7()}/credentials/{firstId}:revoke", null)).StatusCode);

        // Another organization cannot list or revoke them, by host or by route.
        var other = ApiClient("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync($"{baseUrl}/{id}/credentials")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PostAsync($"{baseUrl}/{id}/credentials/{secondId}:revoke", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PostAsync($"/admin/v1/organizations/{OrgB}/applications/{id}/credentials/{secondId}:revoke", null)).StatusCode);
        Assert.True((await TokenAsync("a", clientId, second)).IsSuccessStatusCode);

        // Rotating one named credential ends only that one: the new secret works, the untouched one still works, the rotated one stops at once.
        var named = await client.PostAsJsonAsync($"{baseUrl}/{id}/credentials/{secondId}:rotate", new { overlapHours = 0 });
        Assert.Equal(System.Net.HttpStatusCode.OK, named.StatusCode);
        var third = JsonDocument.Parse(await named.Content.ReadAsStringAsync()).RootElement.GetProperty("secret").GetString()!;
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await TokenAsync("a", clientId, second)).StatusCode);
        Assert.True((await TokenAsync("a", clientId, third)).IsSuccessStatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{baseUrl}/{id}/credentials/{secondId}:rotate", new { overlapHours = 0 })).StatusCode); // already ended
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"{baseUrl}/{id}/credentials/{Guid.CreateVersion7()}:rotate", new { overlapHours = 0 })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await ApiClient("b").PostAsJsonAsync($"{baseUrl}/{id}/credentials/{secondId}:rotate", new { })).StatusCode);
    }

    // ----- Resources (audiences), owner decision 2026-12-08 -----

    private static string NewScope(string prefix) => $"{prefix}.{Guid.NewGuid():N}";

    private static async Task<HttpResponseMessage> SendJsonAsync(HttpClient client, HttpMethod method, string url, object body, string? etag)
    {
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-22")]
    [Trait("AS", "AS-APP-23")]
    [Trait("Category", "Isolation")]
    public async Task The_admin_api_creates_reads_updates_and_deletes_resources_of_its_own_organization_only()
    {
        var client = ApiClient("a");
        var baseUrl = $"/admin/v1/organizations/{OrgA}/resources";
        var linked = await CreateM2mAsync(OrgA);
        var scope = NewScope("orders");
        var identifier = $"https://orders-{Guid.NewGuid():N}.example";
        await RegisterScopesAsync(OrgA, scope);
        await RegisterScopesAsync(OrgB, scope);

        var created = await client.PostAsJsonAsync(baseUrl, new { identifier, name = "Orders API", scopes = (string[])[scope], introspectionClientId = linked.Application.ClientId });
        var createdText = await created.Content.ReadAsStringAsync();
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        var json = JsonDocument.Parse(createdText).RootElement;
        var id = json.GetProperty("id").GetString()!;
        Assert.Equal(identifier, json.GetProperty("identifier").GetString());
        Assert.Equal(linked.Application.ClientId, json.GetProperty("introspectionClientId").GetString());
        Assert.False(json.GetProperty("sensitive").GetBoolean());
        Assert.False(json.TryGetProperty("rowVersion", out _));
        Assert.NotNull(created.Headers.Location);

        var read = await client.GetAsync($"{baseUrl}/{id}");
        Assert.Equal(System.Net.HttpStatusCode.OK, read.StatusCode);
        var etag = read.Headers.ETag!.Tag;
        Assert.Contains(JsonDocument.Parse(await (await client.GetAsync(baseUrl)).Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == id);

        // Update: If-Match required (422), the stale one refused (412), the identifier cannot change (422), a whole new write clears the link.
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await SendJsonAsync(client, HttpMethod.Patch, $"{baseUrl}/{id}", new { identifier, name = "x" }, null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await SendJsonAsync(client, HttpMethod.Patch, $"{baseUrl}/{id}", new { identifier = identifier + "/v2", name = "x" }, etag)).StatusCode);
        var updated = await SendJsonAsync(client, HttpMethod.Patch, $"{baseUrl}/{id}", new { identifier, name = "Orders", scopes = (string[])[scope] }, etag);
        Assert.Equal(System.Net.HttpStatusCode.OK, updated.StatusCode);
        Assert.NotEqual(etag, updated.Headers.ETag!.Tag);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(await updated.Content.ReadAsStringAsync()).RootElement.GetProperty("introspectionClientId").ValueKind);
        Assert.Equal(System.Net.HttpStatusCode.PreconditionFailed, (await SendJsonAsync(client, HttpMethod.Patch, $"{baseUrl}/{id}", new { identifier, name = "Lost" }, etag)).StatusCode);

        var same = NewScope("same");
        await RegisterScopesAsync(OrgA, same);

        // The database keeps a scope to one resource and an identifier to one resource; sensitive and reserved scopes are refused; a public client cannot be linked.
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(baseUrl, new { identifier = identifier + "/other", name = "Other", scopes = (string[])[scope] })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await client.PostAsJsonAsync(baseUrl, new { identifier, name = "Same", scopes = (string[])[same] })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(baseUrl, new { identifier = identifier + "/s", name = "S", sensitive = true })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(baseUrl, new { identifier = identifier + "/r", name = "R", scopes = (string[])["openid"] })).StatusCode);
        var spa = await SendAsync(OrgA, new CreateApplicationCommand("Front", "spa", ["https://front.example/cb"], ["openid"], null, false, null));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(baseUrl, new { identifier = identifier + "/p", name = "P", introspectionClientId = spa.Value.Application.ClientId })).StatusCode);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM apps.resources WHERE organization_id = @o AND identifier LIKE @i || '%'", ("o", OrgA), ("i", identifier)));

        // Another organization: 404 by route and by host, and B's own route cannot see or change A's resource.
        var other = ApiClient("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync($"{baseUrl}/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync($"/admin/v1/organizations/{OrgB}/resources/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.DeleteAsync($"/admin/v1/organizations/{OrgB}/resources/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await SendJsonAsync(other, HttpMethod.Patch, $"/admin/v1/organizations/{OrgB}/resources/{id}", new { identifier, name = "hijack" }, "\"2\"")).StatusCode);
        // The same identifier and scope are free in another organization.
        Assert.Equal(System.Net.HttpStatusCode.Created, (await other.PostAsJsonAsync($"/admin/v1/organizations/{OrgB}/resources", new { identifier, name = "B's", scopes = (string[])[scope] })).StatusCode);

        // Each change is audited in the same transaction (the outbox holds the audit rows here).
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload::text LIKE '%resource.create%' AND payload::text LIKE '%' || @id || '%'", ("o", OrgA), ("id", id)));

        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await client.DeleteAsync($"{baseUrl}/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync($"{baseUrl}/{id}")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.DeleteAsync($"{baseUrl}/{id}")).StatusCode);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM apps.resource_scopes WHERE resource_id = @id", ("id", Guid.Parse(id))));
    }

    private async Task<string> ResourceAsync(Guid org, string identifier, string scope, string? introspectionClient)
    {
        await RegisterScopesAsync(org, scope);
        var created = await SendAsync(org, new CreateResourceCommand(identifier, "Orders API", [scope], null, introspectionClient));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return created.Value.Id.ToString();
    }

    private static async Task<JsonElement> ClaimsOfAsync(HttpResponseMessage tokenResponse)
    {
        var body = await tokenResponse.Content.ReadAsStringAsync();
        Assert.True(tokenResponse.IsSuccessStatusCode, body);
        var token = JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
        return JsonDocument.Parse(Base64UrlEncoder.Decode(token.Split('.')[1])).RootElement;
    }

    private static IReadOnlyList<string> Audiences(JsonElement claims) =>
        !claims.TryGetProperty("aud", out var aud) ? [] : aud.ValueKind == JsonValueKind.Array ? [.. aud.EnumerateArray().Select(a => a.GetString()!)] : [aud.GetString()!];

    [Fact]
    [Trait("FR", "FR-OID-004")]
    [Trait("AS", "AS-OID-23")]
    public async Task An_access_token_is_meant_for_the_resources_that_own_its_scopes_read_at_issue()
    {
        var orders = NewScope("orders");
        var plain = NewScope("plain");
        var app = await CreateM2mAsync(OrgA, orders, plain);
        var identifier = $"https://orders-{Guid.NewGuid():N}.example";

        // Before the resource exists: no audience.
        Assert.Empty(Audiences(await ClaimsOfAsync(await TokenAsync("a", app.Application.ClientId, app.ClientSecret!, orders))));

        var id = await ResourceAsync(OrgA, identifier, orders, null);
        Assert.Equal([identifier], Audiences(await ClaimsOfAsync(await TokenAsync("a", app.Application.ClientId, app.ClientSecret!, orders + " " + plain))));
        Assert.Empty(Audiences(await ClaimsOfAsync(await TokenAsync("a", app.Application.ClientId, app.ClientSecret!, plain))));

        // A resource of another organization with the same scope gives nothing here.
        var bApp = await CreateM2mAsync(OrgB, orders);
        Assert.Empty(Audiences(await ClaimsOfAsync(await TokenAsync("b", bApp.Application.ClientId, bApp.ClientSecret!, orders))));

        // Deleted: the next token has no such audience.
        Assert.True((await SendAsync(OrgA, new DeleteResourceCommand(Guid.Parse(id)))).IsSuccess);
        Assert.Empty(Audiences(await ClaimsOfAsync(await TokenAsync("a", app.Application.ClientId, app.ClientSecret!, orders))));
    }

    [Fact]
    [Trait("FR", "FR-OID-004")]
    [Trait("AS", "AS-OID-23")]
    public async Task A_token_request_that_names_a_resource_is_refused_with_invalid_target()
    {
        var orders = NewScope("orders");
        var app = await CreateM2mAsync(OrgA, orders);
        var identifier = $"https://orders-{Guid.NewGuid():N}.example";
        await ResourceAsync(OrgA, identifier, orders, null);

        var client = _host.GetTestClient();
        client.BaseAddress = new Uri("https://a.auth.localhost");
        var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = app.Application.ClientId, ["client_secret"] = app.ClientSecret!, ["scope"] = orders, ["resource"] = identifier,
        }));

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_target", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    private async Task<JsonElement> IntrospectAsync(string token, string clientId, string secret)
    {
        var client = _host.GetTestClient();
        client.BaseAddress = new Uri("https://a.auth.localhost");
        var response = await client.PostAsync("/connect/introspect", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token, ["token_type_hint"] = "access_token", ["client_id"] = clientId, ["client_secret"] = secret,
        }));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }

    [Fact]
    [Trait("FR", "FR-OID-003")]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-24")]
    public async Task The_linked_client_of_a_resource_introspects_tokens_meant_for_it_and_no_other_client_does()
    {
        var orders = NewScope("orders");
        var billing = NewScope("billing");
        var issuer = await CreateM2mAsync(OrgA, orders);
        var api = await CreateM2mAsync(OrgA);
        var stranger = await CreateM2mAsync(OrgA);
        var billingApi = await CreateM2mAsync(OrgA);
        var identifier = $"https://orders-{Guid.NewGuid():N}.example";
        var id = await ResourceAsync(OrgA, identifier, orders, api.Application.ClientId);
        await ResourceAsync(OrgA, $"https://billing-{Guid.NewGuid():N}.example", billing, billingApi.Application.ClientId);

        var tokenBody = await (await TokenAsync("a", issuer.Application.ClientId, issuer.ClientSecret!, orders)).Content.ReadAsStringAsync();
        var token = JsonDocument.Parse(tokenBody).RootElement.GetProperty("access_token").GetString()!;

        var answer = await IntrospectAsync(token, api.Application.ClientId, api.ClientSecret!);
        Assert.True(answer.GetProperty("active").GetBoolean(), answer.ToString());
        Assert.Equal(issuer.Application.ClientId, answer.GetProperty("sub").GetString());
        Assert.Contains(identifier, Audiences(answer));
        Assert.Equal(orders, answer.GetProperty("scope").GetString());

        Assert.False((await IntrospectAsync(token, stranger.Application.ClientId, stranger.ClientSecret!)).GetProperty("active").GetBoolean());
        Assert.False((await IntrospectAsync(token, billingApi.Application.ClientId, billingApi.ClientSecret!)).GetProperty("active").GetBoolean());
        Assert.True((await IntrospectAsync(token, issuer.Application.ClientId, issuer.ClientSecret!)).GetProperty("active").GetBoolean()); // the presenter, as before

        // Once the link is cleared the resource's client is refused at once.
        var current = await SendAsync(OrgA, new UpdateResourceCommand(Guid.Parse(id), identifier, "Orders API", [orders], null, null, IfMatch: 1));
        Assert.True(current.IsSuccess, current.IsFailure ? current.Error.Code : null);
        Assert.False((await IntrospectAsync(token, api.Application.ClientId, api.ClientSecret!)).GetProperty("active").GetBoolean());
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-01")]
    public async Task The_admin_api_patches_name_scopes_grants_and_first_party_with_merge_semantics()
    {
        var client = ApiClient("a");
        var baseUrl = $"/admin/v1/organizations/{OrgA}/applications";
        var created = await client.PostAsJsonAsync(baseUrl, new { name = "Portal", type = "web", redirectUris = (string[])["https://portal.example.com/cb"], scopes = (string[])["openid"] });
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("application").GetProperty("id").GetString()!;

        async Task<string> ETagAsync() => (await client.GetAsync($"{baseUrl}/{id}")).Headers.ETag!.Tag;
        async Task<HttpResponseMessage> PatchAsync(object body, string? etag)
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"{baseUrl}/{id}") { Content = JsonContent.Create(body) };
            if (etag is not null) { request.Headers.TryAddWithoutValidation("If-Match", etag); }
            return await client.SendAsync(request);
        }

        var first = await ETagAsync();
        var patched = await PatchAsync(new { name = "Portal 2", scopes = (string[])["openid", "profile"], firstParty = true }, first);
        Assert.Equal(System.Net.HttpStatusCode.OK, patched.StatusCode);
        var second = patched.Headers.ETag!.Tag;
        Assert.NotEqual(first, second);
        Assert.Equal(second, await ETagAsync()); // the ETag of the patch response is the one a later GET shows
        var read = JsonDocument.Parse(await (await client.GetAsync($"{baseUrl}/{id}")).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Portal 2", read.GetProperty("name").GetString());
        Assert.Equal(2, read.GetProperty("allowedScopes").GetArrayLength());
        Assert.True(read.GetProperty("firstParty").GetBoolean());
        Assert.Equal("web", read.GetProperty("type").GetString()); // untouched
        Assert.False(read.TryGetProperty("rowVersion", out _)); // the version is the ETag only

        // A stale ETag is 409, a missing one 422; neither changes anything.
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PatchAsync(new { name = "Lost update" }, first)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(new { name = "No header" }, null)).StatusCode);

        // Invalid values are refused and change nothing; an empty patch and an unknown application are refused too.
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(new { scopes = (string[])["*"] }, second)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(new { grantTypes = (string[])["password"] }, second)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(new { name = "" }, second)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await PatchAsync(new { }, second)).StatusCode);
        Assert.Equal("Portal 2", JsonDocument.Parse(await (await client.GetAsync($"{baseUrl}/{id}")).Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString());
        using (var unknown = new HttpRequestMessage(HttpMethod.Patch, $"{baseUrl}/{Guid.NewGuid()}") { Content = JsonContent.Create(new { name = "x" }) })
        {
            unknown.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.SendAsync(unknown)).StatusCode);
        }

        var other = ApiClient("b");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PatchAsJsonAsync($"{baseUrl}/{id}", new { name = "hijack" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PatchAsJsonAsync($"/admin/v1/organizations/{OrgB}/applications/{id}", new { name = "hijack" })).StatusCode);
    }
}
