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
using Synvro.Modules.OidcFederation.Api;
using Synvro.Modules.OidcFederation.Application;
using Synvro.Modules.OidcFederation.Domain;
using Synvro.Modules.OidcFederation.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The admin API of module 014 over HTTP, on a real database (FR-FED-001, AS-FED-01).</summary>
[Collection("postgres")]
[Trait("FR", "FR-FED-001")]
[Trait("AS", "AS-FED-01")]
public sealed class FederationApiTests(PostgresFixture pg) : IAsyncLifetime
{
    private const string Secret = "s3cret-from-the-provider";

    private readonly Guid _orgA = Guid.CreateVersion7();
    private readonly Guid _orgB = Guid.CreateVersion7();
    private readonly Guid _platform = Guid.CreateVersion7();

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier
    {
        public HashSet<string> Denied { get; } = [];

        public bool SteppedUp { get; set; } = true;

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(!Denied.Contains(permission));

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(SteppedUp);
    }

    private sealed class Platform(IOrganizationContextAccessor context, Guid platform) : IPlatformCaller
    {
        public Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken) => Task.FromResult(context.Current?.OrganizationId.Value == platform);
    }

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-federation-api";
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
            Stored[path] = values["client_secret"];
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken)
        {
            Stored.Remove(path);
            return Task.CompletedTask;
        }
    }

    private sealed class Discovery : IProviderDiscovery
    {
        public string TokenEndpoint { get; set; } = "https://idp.example/token";

        public Task<Result<ProviderMetadata>> FetchAsync(string discoveryUrl, CancellationToken cancellationToken)
        {
            var issuer = discoveryUrl.Replace("/.well-known/openid-configuration", string.Empty, StringComparison.Ordinal);
            return Task.FromResult(discoveryUrl.Contains("down", StringComparison.Ordinal)
                ? Result.Failure<ProviderMetadata>(Error.Validation("idp.discovery_failed", "The provider's discovery document could not be read."))
                : Result.Success(new ProviderMetadata(issuer, "https://idp.example/authorize", TokenEndpoint, "https://idp.example/keys", null, ["code"], ["S256"], ["RS256"], null)));
        }
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private IHost _host = null!;
    private readonly Allow _allow = new();
    private readonly Vault _vault = new();
    private readonly Discovery _discovery = new();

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
                    s.AddOidcFederationModule(allowPrivateNetworks: false, "secret");
                    s.AddSingleton(TimeProvider.System);
                    s.AddScoped<Synvro.Modules.UsersCredentials.Contracts.IFederatedUsers, Synvro.Modules.UsersCredentials.Infrastructure.PostgresFederatedUsers>();
                    s.AddSingleton<IProviderDiscovery>(_discovery);
                    s.AddSingleton<ISecretVault>(_vault);
                    s.AddScoped<IPlatformCaller>(sp => new Platform(sp.GetRequiredService<IOrganizationContextAccessor>(), _platform));
                    s.AddSingleton<IPermissionAuthorizer>(_allow);
                    s.AddSingleton<IStepUpVerifier>(_allow);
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
                            "a.auth.localhost" => (_orgA, "a"),
                            "b.auth.localhost" => (_orgB, "b"),
                            _ => (_platform, "platform"),
                        };
                        http.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), slug, new Uri($"https://{slug}.auth.localhost/")));
                        await next(http);
                    });
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapFederationApi());
                }))
            .StartAsync();

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient Client(string organization = "a") => new(_host.GetTestServer().CreateHandler()) { BaseAddress = new Uri($"https://{organization}.auth.localhost") };

    private static string Url(Guid org, string tail = "") => $"/admin/v1/organizations/{org}/identity-providers{tail}";

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static object New(string alias = "corp", string issuer = "https://idp.example", string? secret = Secret) =>
        new { alias, displayName = "Corp sign-in", type = "oidc", issuer, clientId = "client-1", clientSecret = secret };

    private static async Task<string> CodeAsync(HttpResponseMessage response) => (await BodyAsync(response)).GetProperty("code").GetString()!;

    private static HttpRequestMessage Patch(Guid org, object body, string? ifMatch) =>
        new(HttpMethod.Patch, Url(org, "/corp")) { Content = Json(body), Headers = { { "If-Match", ifMatch ?? string.Empty } } };

    private async Task<long> RowsAsync(string sql)
    {
        await using var command = pg.App.CreateCommand(sql);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task A_provider_is_registered_with_its_secret_in_the_store_and_never_returned()
    {
        var created = await Client().PostAsync(Url(_orgA), Json(New()));

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var text = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        var reference = (await BodyAsync(created)).GetProperty("secretRef").GetString()!;
        Assert.StartsWith($"bao://secret/organizations/{_orgA:D}/identity-providers/", reference, StringComparison.Ordinal);
        Assert.Equal(Secret, Assert.Single(_vault.Stored).Value);

        var read = await Client().GetAsync(Url(_orgA, "/corp"));
        Assert.Equal("\"1\"", read.Headers.ETag!.Tag);
        Assert.Equal("deny", (await BodyAsync(read)).GetProperty("firstLoginPolicy").GetString());
        Assert.Single((await BodyAsync(await Client().GetAsync(Url(_orgA)))).GetProperty("items").EnumerateArray());

        var again = await Client().PostAsync(Url(_orgA), Json(New()));
        Assert.Equal("idp.alias_taken", await CodeAsync(again));
    }

    [Fact]
    [Trait("Category", "Isolation")]
    public async Task Another_organization_sees_and_changes_nothing_of_it()
    {
        await Client().PostAsync(Url(_orgA), Json(New()));
        var b = Client("b");

        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(Url(_orgA, "/corp"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync(Url(_orgA), Json(New("mine")))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(Url(_orgB, "/corp"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync(Url(_orgB, "/corp"))).StatusCode);
        Assert.Empty((await BodyAsync(await b.GetAsync(Url(_orgB)))).GetProperty("items").EnumerateArray());
        // Without the organization set, row-level security shows the application role no row at all.
        Assert.Equal(0, await RowsAsync("SELECT count(*) FROM federation.identity_providers"));
    }

    [Fact]
    public async Task What_cannot_be_kept_safely_is_refused_and_nothing_is_stored()
    {
        Assert.Equal("idp.client_secret_invalid", await CodeAsync(await Client().PostAsync(Url(_orgA), Json(New(secret: null)))));
        Assert.Equal("idp.issuer_invalid", await CodeAsync(await Client().PostAsync(Url(_orgA), Json(New(issuer: "http://idp.example")))));
        Assert.Equal("idp.discovery_failed", await CodeAsync(await Client().PostAsync(Url(_orgA), Json(New(issuer: "https://down.example")))));
        Assert.Equal("idp.not_for_platform", await CodeAsync(await Client("platform").PostAsync(Url(_platform), Json(New()))));

        _allow.SteppedUp = false;
        Assert.Equal("auth.step_up_required", await CodeAsync(await Client().PostAsync(Url(_orgA), Json(New()))));
        _allow.SteppedUp = true;
        _allow.Denied.Add("idp.manage");
        Assert.Equal(HttpStatusCode.Forbidden, (await Client().PostAsync(Url(_orgA), Json(New()))).StatusCode);
        _allow.Denied.Add("idp.read");
        Assert.Equal(HttpStatusCode.Forbidden, (await Client().GetAsync(Url(_orgA))).StatusCode);

        Assert.Empty(_vault.Stored);
    }

    [Fact]
    public async Task A_change_needs_the_version_read_and_a_new_token_address_needs_the_secret_again()
    {
        var client = Client();
        await client.PostAsync(Url(_orgA), Json(New()));

        Assert.Equal("request.if_match_required", await CodeAsync(await client.SendAsync(Patch(_orgA, new { enabled = false }, null))));
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(Patch(_orgA, new { enabled = false }, "\"9\""))).StatusCode);
        Assert.Equal("idp.immutable", await CodeAsync(await client.SendAsync(Patch(_orgA, new { issuer = "https://other.example" }, "\"1\""))));

        var disabled = await client.SendAsync(Patch(_orgA, new { enabled = false }, "\"1\""));
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal("\"2\"", disabled.Headers.ETag!.Tag);
        Assert.False((await BodyAsync(disabled)).GetProperty("enabled").GetBoolean());

        _discovery.TokenEndpoint = "https://elsewhere.example/token";
        var discovered = await BodyAsync(await client.PostAsync(Url(_orgA, "/corp:discover"), null));
        Assert.Contains("secret", discovered.GetProperty("warnings")[0].GetString(), StringComparison.Ordinal);
        var moved = new { discoveryUrl = "https://idp.example/v2/.well-known/openid-configuration" };
        // The issuer named at the new address differs from the configured one, so it is refused before anything is sent anywhere.
        Assert.Equal("idp.discovery_issuer_mismatch", await CodeAsync(await client.SendAsync(Patch(_orgA, moved, "\"2\""))));
    }

    [Fact]
    public async Task Removing_a_provider_removes_its_secret()
    {
        var client = Client();
        await client.PostAsync(Url(_orgA), Json(New()));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Url(_orgA, "/corp"))).StatusCode);

        Assert.Empty(_vault.Stored);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Url(_orgA, "/corp"))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-FED-004")]
    [Trait("AS", "AS-FED-06")]
    public async Task An_administrator_sees_and_removes_a_persons_links_in_their_own_organization_only()
    {
        await Client().PostAsync(Url(_orgA), Json(New()));
        var user = Guid.CreateVersion7();
        await using (var seed = pg.Migrator.CreateCommand(
            "INSERT INTO users.users (id, organization_id, username, status) VALUES (@u, @o, 'linked-' || @u::text, 'Active'); " +
            "INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm) VALUES (@u, @o, 'x', 'pbkdf2-sha256'); " +
            "INSERT INTO federation.external_accounts (id, organization_id, user_id, idp_id, subject) SELECT gen_random_uuid(), @o, @u, id, 'sub-9' FROM federation.identity_providers WHERE organization_id = @o"))
        {
            seed.Parameters.AddWithValue("u", user);
            seed.Parameters.AddWithValue("o", _orgA);
            await seed.ExecuteNonQueryAsync();
        }

        var path = $"/admin/v1/organizations/{_orgA}/users/{user}/linked-accounts";
        var listed = Assert.Single((await BodyAsync(await Client().GetAsync(path))).GetProperty("items").EnumerateArray());
        var link = listed.GetProperty("id").GetGuid();
        Assert.Equal("corp", listed.GetProperty("alias").GetString());
        Assert.DoesNotContain("sub-9", listed.GetRawText(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").GetAsync(path)).StatusCode);
        Assert.Empty((await BodyAsync(await Client("b").GetAsync($"/admin/v1/organizations/{_orgB}/users/{user}/linked-accounts"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await Client("b").DeleteAsync($"/admin/v1/organizations/{_orgB}/users/{user}/linked-accounts/{link}")).StatusCode);

        _allow.SteppedUp = false;
        Assert.Equal("auth.step_up_required", await CodeAsync(await Client().DeleteAsync($"{path}/{link}")));
        _allow.SteppedUp = true;
        _allow.Denied.Add("user.update");
        Assert.Equal(HttpStatusCode.Forbidden, (await Client().DeleteAsync($"{path}/{link}")).StatusCode);
        _allow.Denied.Clear();

        Assert.Equal(HttpStatusCode.NoContent, (await Client().DeleteAsync($"{path}/{link}")).StatusCode);
        Assert.Empty((await BodyAsync(await Client().GetAsync(path))).GetProperty("items").EnumerateArray());
    }
}
