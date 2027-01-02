using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>Module 007 on OpenIddict (ADR-003): per-organization issuer, JWKS and client credentials, through a real HTTP pipeline (TestServer).</summary>
[Collection("postgres")]
public sealed class ProtocolTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    /// <summary>Stand-in for module 001's resolution: organization from the request host only.</summary>
    private sealed class HostAccessor(IHttpContextAccessor http) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => http.HttpContext?.Request.Host.Host switch
        {
            "a.auth.localhost" => new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")),
            "b.auth.localhost" => new Ctx(new OrganizationId(OrgB), "b", new Uri("https://b.auth.localhost/")),
            _ => null,
        };
    }

    private sealed class Clients : IProtocolClientDirectory
    {
        public Task<ProtocolClient?> AuthenticateAsync(Guid organizationId, string clientId, string? clientSecret, CancellationToken ct)
        {
            var known = organizationId == OrgA && clientId == "orders-api" && clientSecret == "s3cret-a"
                || organizationId == OrgB && clientId == "orders-api" && clientSecret == "s3cret-b";
            return Task.FromResult<ProtocolClient?>(known ? new ProtocolClient(clientId, new HashSet<string> { "orders.read" }) : null);
        }

        public Task<ProtocolApplication?> FindAsync(Guid organizationId, string clientId, CancellationToken ct) =>
            Task.FromResult<ProtocolApplication?>(clientId == "orders-api" && (organizationId == OrgA || organizationId == OrgB)
                ? new ProtocolApplication(clientId, true, true, [], new HashSet<string> { "orders.read" }, new HashSet<string> { "client_credentials" })
                : null);
    }

    private IHost _host = null!;

    public async Task InitializeAsync() => _host = await StartAsync(new Clients());

    public async Task DisposeAsync()
    {
        _host.Dispose();
        await Task.CompletedTask;
    }

    private async Task<IHost> StartAsync(IProtocolClientDirectory? clients)
    {
        return await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddHttpContextAccessor();
                    s.AddScoped<IOrganizationContextAccessor, HostAccessor>();
                    s.AddProtocolModule(new ProtocolOptions(RequireHttps: false));
                    s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                    s.AddSingleton<NpgsqlDataSource>(pg.App);
                    s.AddSingleton<Synvro.Modules.Sessions.Contracts.ISessionService>(new NoSessions());
                    if (clients is not null)
                    {
                        s.AddSingleton(clients);
                    }
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(_ => { });
                    app.UseProtocol();
                }))
            .StartAsync();
    }

    private HttpClient Client(string organization)
    {
        var c = _host.GetTestClient();
        c.BaseAddress = new Uri($"https://{organization}.auth.localhost");
        return c;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static Task<HttpResponseMessage> TokenAsync(HttpClient client, string grant, string? clientId, string? secret, string? scope = null)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = grant };
        if (clientId is not null) { form["client_id"] = clientId; }
        if (secret is not null) { form["client_secret"] = secret; }
        if (scope is not null) { form["scope"] = scope; }
        return client.PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    // AS-OID-01: issuer equals the organization issuer exactly; endpoints on the organization host; only enabled grants and algorithms.
    [Fact]
    [Trait("FR", "FR-OID-001")]
    [Trait("AS", "AS-OID-01")]
    public async Task Discovery_advertises_the_organization_issuer_and_only_enabled_features()
    {
        var response = await Client("a").GetAsync("/.well-known/openid-configuration");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var doc = await JsonAsync(response);

        Assert.Equal("https://a.auth.localhost/", doc.GetProperty("issuer").GetString());
        Assert.StartsWith("https://a.auth.localhost/", doc.GetProperty("jwks_uri").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("https://a.auth.localhost/", doc.GetProperty("token_endpoint").GetString(), StringComparison.Ordinal);
        var grants = doc.GetProperty("grant_types_supported").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["authorization_code", "client_credentials", "refresh_token"], grants.Order());
        var algs = doc.GetProperty("id_token_signing_alg_values_supported").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["ES256", "RS256"], algs.Order(StringComparer.Ordinal));

        // Client libraries decide from this what to ask for, and the conformance suite skips what is not named: the standard scopes that work are listed, and only the
        // ways of authenticating a client that a client can be given: a secret or a signed assertion (FR-APP-002).
        static IEnumerable<string?> Values(System.Text.Json.JsonElement json, string name) => json.GetProperty(name).EnumerateArray().Select(e => e.GetString());
        Assert.Equal(["email", "groups", "offline_access", "openid", "permissions", "profile", "roles"], Values(doc, "scopes_supported").Order(StringComparer.Ordinal));
        Assert.Equal(["urn:synvro:acr:sf", "urn:synvro:acr:mfa"], Values(doc, "acr_values_supported"));
        foreach (var endpoint in new[] { "token", "introspection", "revocation" })
        {
            Assert.Equal(["client_secret_basic", "client_secret_post", "private_key_jwt"], Values(doc, $"{endpoint}_endpoint_auth_methods_supported").Order(StringComparer.Ordinal));
            Assert.Equal(["ES256", "RS256", "PS256"], Values(doc, $"{endpoint}_endpoint_auth_signing_alg_values_supported"));
        }

        foreach (var claim in new[] { "sub", "name", "preferred_username", "locale", "zoneinfo", "email", "email_verified" })
        {
            Assert.Contains(claim, Values(doc, "claims_supported"));
        }
    }

    [Fact]
    [Trait("FR", "FR-OID-001")]
    public async Task Each_organization_has_its_own_issuer_and_keys_and_no_private_material_is_published()
    {
        var a = await JsonAsync(await Client("a").GetAsync("/connect/jwks"));
        var b = await JsonAsync(await Client("b").GetAsync("/connect/jwks"));

        var keyA = a.GetProperty("keys")[0];
        var keyB = b.GetProperty("keys")[0];
        Assert.NotEqual(keyA.GetProperty("kid").GetString(), keyB.GetProperty("kid").GetString());
        Assert.NotEqual(keyA.GetProperty("x").GetString(), keyB.GetProperty("x").GetString());
        Assert.Equal("ES256", keyA.GetProperty("alg").GetString());
        Assert.All(new[] { a, b }, doc => Assert.All(doc.GetProperty("keys").EnumerateArray(), k => Assert.False(k.TryGetProperty("d", out _))));
        Assert.Equal("https://b.auth.localhost/", (await JsonAsync(await Client("b").GetAsync("/.well-known/openid-configuration"))).GetProperty("issuer").GetString());
    }

    // AS-OID-03: password (and any grant that is not enabled) is unsupported for every client.
    [Theory]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-03")]
    [InlineData("password")]
    [InlineData("implicit")]
    [InlineData("urn:ietf:params:oauth:grant-type:jwt-bearer")]
    public async Task Disabled_grants_are_unsupported(string grant)
    {
        var response = await TokenAsync(Client("a"), grant, "orders-api", "s3cret-a");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("unsupported_grant_type", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    [Trait("FR", "FR-OID-002")]
    public async Task Client_credentials_issue_a_signed_token_for_the_organization_only()
    {
        var response = await TokenAsync(Client("a"), "client_credentials", "orders-api", "s3cret-a", "orders.read");
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await JsonAsync(response);
        Assert.Equal("Bearer", body.GetProperty("token_type").GetString(), ignoreCase: true);
        Assert.InRange(body.GetProperty("expires_in").GetInt32(), 1, 600);
        var token = body.GetProperty("access_token").GetString()!;

        var jwks = new JsonWebKeySet(await (await Client("a").GetAsync("/connect/jwks")).Content.ReadAsStringAsync());
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "https://a.auth.localhost/",
            IssuerSigningKeys = jwks.GetSigningKeys(),
            ValidateAudience = false,
        });
        Assert.True(result.IsValid, result.Exception?.Message);
        Assert.Equal("orders-api", ((JsonWebToken)result.SecurityToken).Subject);
        Assert.Contains("orders.read", ((JsonWebToken)result.SecurityToken).GetClaim("scope").Value.Split(' '));
    }

    // AS-OID-14: a scope the client is not authorised for is refused.
    [Fact]
    [Trait("FR", "FR-OID-002")]
    [Trait("AS", "AS-OID-14")]
    public async Task A_scope_outside_the_clients_authorisation_is_refused()
    {
        var response = await TokenAsync(Client("a"), "client_credentials", "orders-api", "s3cret-a", "orders.read orders.write");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_scope", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Theory]
    [Trait("FR", "FR-OID-002")]
    [InlineData("orders-api", "wrong")]
    [InlineData("unknown-client", "s3cret-a")]
    public async Task Bad_client_credentials_fail_uniformly(string clientId, string? secret)
    {
        var response = await TokenAsync(Client("a"), "client_credentials", clientId, secret);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_client", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    // A missing secret is rejected by OpenIddict itself, identically for known and unknown clients, so it reveals nothing about which clients exist.
    [Theory]
    [Trait("FR", "FR-OID-002")]
    [InlineData("orders-api")]
    [InlineData("unknown-client")]
    public async Task A_missing_secret_is_rejected_the_same_way_for_known_and_unknown_clients(string clientId)
    {
        var response = await TokenAsync(Client("a"), "client_credentials", clientId, secret: null);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    // BR / ADR-003: a token from organization A is rejected by B (signature, even though the client_id is the same in both).
    [Fact]
    [Trait("FR", "FR-OID-001")]
    [Trait("AS", "AS-OID-01")]
    public async Task A_token_from_one_organization_is_rejected_by_the_other()
    {
        var token = (await JsonAsync(await TokenAsync(Client("a"), "client_credentials", "orders-api", "s3cret-a", "orders.read"))).GetProperty("access_token").GetString()!;
        var jwksB = new JsonWebKeySet(await (await Client("b").GetAsync("/connect/jwks")).Content.ReadAsStringAsync());

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "https://b.auth.localhost/",
            IssuerSigningKeys = jwksB.GetSigningKeys(),
            ValidateAudience = false,
        });

        Assert.False(result.IsValid);
    }

    // Same client_id in two organizations: A's secret does not work at B (BRS-v1.1 A-03).
    [Fact]
    [Trait("FR", "FR-OID-002")]
    public async Task The_same_client_id_is_resolved_per_organization()
    {
        Assert.Equal(System.Net.HttpStatusCode.OK, (await TokenAsync(Client("b"), "client_credentials", "orders-api", "s3cret-b")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await TokenAsync(Client("b"), "client_credentials", "orders-api", "s3cret-a")).StatusCode);
    }

    // Deny by default: until module 008 registers real clients nobody can obtain a token.
    [Fact]
    [Trait("FR", "FR-OID-002")]
    public async Task Without_a_client_directory_every_client_is_refused()
    {
        using var host = await StartAsync(clients: null);
        var client = host.GetTestClient();
        client.BaseAddress = new Uri("https://a.auth.localhost");

        var response = await TokenAsync(client, "client_credentials", "orders-api", "s3cret-a");

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Constitution I: no organization context means no options, never another organization's.
    [Fact]
    [Trait("FR", "FR-OID-001")]
    public async Task A_request_without_organization_context_is_refused()
    {
        var client = _host.GetTestClient();
        client.BaseAddress = new Uri("https://unknown.auth.localhost");

        var response = await client.GetAsync("/.well-known/openid-configuration");

        Assert.False(response.IsSuccessStatusCode);
    }
}

internal sealed class NoSessions : Synvro.Modules.Sessions.Contracts.ISessionService
{
    public Task<Synvro.Modules.Sessions.Contracts.CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken ct) => throw new NotSupportedException();

    public Task<Synvro.Modules.Sessions.Contracts.SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken ct) => Task.FromResult<Synvro.Modules.Sessions.Contracts.SessionInfo?>(null);

    public Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken ct) => Task.FromResult(false);

    public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken ct) => Task.FromResult(0);
}
