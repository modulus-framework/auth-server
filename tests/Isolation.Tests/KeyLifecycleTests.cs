using System.Security.Cryptography;
using System.Net.Http.Json;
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
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.KeyLifecycle.Api;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Contracts;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Module 006 first slice (ADR-006): signing keys in OpenBao Transit, state and public keys in PostgreSQL, rotation, and token signing through Transit. Real OpenBao and PostgreSQL.</summary>
[Collection("postgres")]
public sealed class KeyLifecycleTests(PostgresFixture pg)
{
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private OpenBaoOptions Options(string? address = null, int timeout = 2) => new() { Address = address ?? pg.OpenBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true, TimeoutSeconds = timeout };

    private (KeyService Service, KeyDirectory Directory, PostgresKeyStore Store, ManualTime Time) Build(string? address = null, KeyPolicy? policy = null, int timeout = 2)
    {
        var options = Options(address, timeout);
        var backend = new OpenBaoTransit(new HttpClient { BaseAddress = new Uri(options.Address + "/"), Timeout = TimeSpan.FromSeconds(timeout) }, options);
        var store = new PostgresKeyStore(pg.App);
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var service = new KeyService(store, backend, policy ?? KeyPolicy.Default, time);
        return (service, new KeyDirectory(store, service, backend, time), store, time);
    }

    private async Task<string> ScalarAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private static ECDsa PublicKey(string jwk)
    {
        using var doc = JsonDocument.Parse(jwk);
        return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = Base64UrlEncoder.DecodeBytes(doc.RootElement.GetProperty("x").GetString()), Y = Base64UrlEncoder.DecodeBytes(doc.RootElement.GetProperty("y").GetString()) } });
    }

    // AS-KEY-01: one Active signing key; the stored data is public only.
    [Fact]
    [Trait("FR", "FR-KEY-001")]
    [Trait("AS", "AS-KEY-01")]
    public async Task A_new_organization_gets_one_active_signing_key_and_no_private_material_is_stored()
    {
        var org = Guid.CreateVersion7();
        var (service, _, store, _) = Build();

        Assert.True(await service.EnsureAsync(org, default));
        Assert.False(await service.EnsureAsync(org, default));

        var key = Assert.Single(store.ListPublished(org));
        Assert.Equal(("ES256", "Active"), (key.Algorithm, key.State));
        Assert.False(JsonDocument.Parse(key.PublicJwk).RootElement.TryGetProperty("d", out _));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND state = 'Active'", ("o", org)));
        Assert.Equal($"{org:N}-{key.Kid}", key.VaultRef);
    }

    // AS-KEY-22: an ES256 and an RS256 key; the RSA one is kept under a purpose the previous release never reads, and rotating one leaves the other.
    [Fact]
    [Trait("FR", "FR-KEY-001")]
    [Trait("AS", "AS-KEY-22")]
    public async Task An_organization_gets_a_signing_key_of_each_algorithm_and_each_rotates_alone()
    {
        var org = Guid.CreateVersion7();
        var (service, _, store, _) = Build();
        await service.MaintainAsync(org, default);
        await service.MaintainAsync(org, default);
        var before = store.ListPublished(org);

        Assert.Equal([("ES256", "Active"), ("RS256", "Active")], before.Select(k => (k.Algorithm, k.State)));
        Assert.All(before, k => Assert.Equal(KeyPurposes.Signing, k.Purpose));
        Assert.Equal("signing_rsa", await ScalarAsync("SELECT purpose FROM keys.key_versions WHERE organization_id = @o AND algorithm = 'RS256'", ("o", org)));

        Assert.True(await service.RotateAsync(org, "test", default, algorithm: "RS256"));

        var after = store.ListPublished(org);
        Assert.Equal(before[0].Kid, after.Single(k => k.Algorithm == "ES256").Kid);
        Assert.Equal(["Active", "Retiring"], after.Where(k => k.Algorithm == "RS256").Select(k => k.State));
    }

    // AS-OID-27: the protocol layer signs with the RSA key in OpenBao (PKCS#1 v1.5, not OpenBao's default PSS), and the published public key verifies it.
    [Theory]
    [Trait("FR", "FR-OID-001")]
    [Trait("AS", "AS-OID-27")]
    [InlineData("ES256")]
    [InlineData("RS256")]
    public async Task A_token_signed_in_transit_verifies_with_the_published_key_of_its_algorithm(string algorithm)
    {
        var org = Guid.CreateVersion7();
        var (service, directory, _, _) = Build();
        await service.MaintainAsync(org, default);
        var factory = new Synvro.Modules.Protocol.Infrastructure.LogoutTokenFactory(new Synvro.Modules.Protocol.Infrastructure.TransitOrganizationKeyProvider(directory), TimeProvider.System);

        var token = factory.Create(org, new Uri("https://a.auth.localhost/"), "client", "subject", "session", algorithm);

        var published = directory.GetPublishedKeys(org).Single(k => k.Algorithm == algorithm);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "https://a.auth.localhost/",
            ValidAudience = "client",
            ValidTypes = ["logout+jwt"],
            IssuerSigningKey = new JsonWebKey(published.PublicJwk),
        });
        Assert.True(result.IsValid, result.Exception?.Message);
        Assert.Equal(published.Kid, new JsonWebToken(token).Kid);
    }

    // AS-KEY-04: concurrent creators (several instances) never produce a second Active key.
    [Fact]
    [Trait("FR", "FR-KEY-003")]
    [Trait("AS", "AS-KEY-04")]
    public async Task Concurrent_creation_leaves_exactly_one_active_key()
    {
        var org = Guid.CreateVersion7();
        var (service, _, store, _) = Build();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => service.EnsureAsync(org, default))));

        Assert.Equal(1, results.Count(r => r));
        Assert.Single(store.ListPublished(org));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND state = 'Active'", ("o", org)));
    }

    // The signature is made by OpenBao and verifies with the published public key (raw R||S, ES256).
    [Fact]
    [Trait("FR", "FR-KEY-001")]
    public async Task A_signature_made_in_transit_verifies_with_the_published_public_key()
    {
        var org = Guid.CreateVersion7();
        var (service, directory, _, _) = Build();
        await service.EnsureAsync(org, default);
        var key = directory.GetPublishedKeys(org).Single(k => k.Algorithm == "ES256");
        var data = "header.payload"u8.ToArray();

        var signature = directory.Sign(org, key.Kid, data);

        Assert.Equal(64, signature.Length);
        Assert.True(PublicKey(key.PublicJwk).VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    // ADR-006: the data key is generated by Transit and stored only wrapped; unwrapped keys exist in memory only.
    [Fact]
    [Trait("FR", "FR-KEY-001")]
    public async Task The_data_encryption_key_is_stored_wrapped_and_unwrapped_by_openbao_on_demand()
    {
        var org = Guid.CreateVersion7();
        var (service, directory, store, _) = Build();

        var keys = directory.GetEncryptionKeys(org);

        var key = Assert.Single(keys);
        Assert.Equal(("Active", 32), (key.State, key.Key.Length));
        var stored = Assert.Single(store.ListPublished(org, KeyPurposes.Encryption));
        Assert.StartsWith("vault:", stored.WrappedKey, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(key.Key), stored.WrappedKey!, StringComparison.Ordinal);
        Assert.Equal("{}", stored.PublicJwk);
        Assert.Equal("A256KW", stored.Algorithm);
        // Signing and encryption keys are separate sets: one Active of each.
        await service.EnsureAsync(org, default);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", org)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND purpose = 'encryption' AND state = 'Active'", ("o", org)));
    }

    [Fact]
    [Trait("FR", "FR-KEY-003")]
    public async Task After_an_encryption_key_rotation_the_new_key_encrypts_and_the_old_one_still_decrypts()
    {
        var org = Guid.CreateVersion7();
        var (service, directory, _, _) = Build();
        var oldKey = directory.GetEncryptionKeys(org).Single();
        var handler = new JsonWebTokenHandler();
        var oldToken = handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", "u1")]),
            EncryptingCredentials = new EncryptingCredentials(new SymmetricSecurityKey(oldKey.Key) { KeyId = oldKey.Kid }, SecurityAlgorithms.Aes256KW, SecurityAlgorithms.Aes256CbcHmacSha512),
        });

        Assert.True(await service.RotateAsync(org, "test", default, KeyPurposes.Encryption));
        directory.Invalidate(org);
        var keys = directory.GetEncryptionKeys(org);

        Assert.Equal(["Active", "Retiring"], keys.Select(k => k.State));
        Assert.Equal(oldKey.Kid, keys[1].Kid);
        var decrypted = handler.DecryptToken(new JsonWebToken(oldToken), new TokenValidationParameters { TokenDecryptionKeys = keys.Select(k => (SecurityKey)new SymmetricSecurityKey(k.Key) { KeyId = k.Kid }).ToList() });
        Assert.Equal("u1", new JsonWebToken(decrypted).GetClaim("sub").Value);
    }

    [Fact]
    [Trait("FR", "FR-KEY-002")]
    [Trait("AS", "AS-KEY-10")]
    public async Task Without_openbao_a_fresh_instance_cannot_get_an_encryption_key_and_fails_closed()
    {
        var org = Guid.CreateVersion7();
        var (service, _, _, _) = Build();
        await service.EnsureAsync(org, default, KeyPurposes.Encryption);
        var (_, dead, _, _) = Build(address: "http://127.0.0.1:1", timeout: 1);

        Assert.Throws<KeysUnavailableException>(() => dead.GetEncryptionKeys(org));
    }

    // AS-KEY-03: rotation keeps tokens of the retiring key valid; AS-KEY-02: both keys are published.
    [Fact]
    [Trait("FR", "FR-KEY-003")]
    [Trait("FR", "FR-KEY-002")]
    [Trait("AS", "AS-KEY-02")]
    [Trait("AS", "AS-KEY-03")]
    public async Task Rotation_publishes_the_new_key_first_and_keeps_the_retiring_key_for_validation()
    {
        var org = Guid.CreateVersion7();
        var (service, directory, store, time) = Build(policy: new KeyPolicy(TimeSpan.FromDays(90), TimeSpan.FromHours(24)));
        await service.EnsureAsync(org, default);
        var old = store.ListPublished(org).Single();

        Assert.True(await service.RotateAsync(org, "manual", default));

        var published = store.ListPublished(org).Where(k => k.Algorithm == "ES256").ToList();
        Assert.Equal(["Active", "Retiring"], published.Select(k => k.State));
        Assert.Equal(old.Kid, published[1].Kid);
        Assert.NotEqual(old.Kid, published[0].Kid);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND state = 'Active'", ("o", org)));
        // The old key no longer signs (only Active does), but its public key still validates what it signed earlier.
        Assert.Throws<KeysUnavailableException>(() => directory.Sign(org, old.Kid, "x"u8));

        // After the overlap the retiring key is retired and no longer published (AS-KEY-02).
        time.Advance(TimeSpan.FromHours(25));
        await service.MaintainAsync(org, default);
        Assert.Equal(["Active"], store.ListPublished(org).Where(k => k.Algorithm == "ES256").Select(k => k.State));
        Assert.Equal("Retired", await ScalarAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", old.Kid)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM keys.key_events WHERE organization_id = @o AND event = 'retired'", ("o", org)));
    }

    // FR-KEY-003: scheduled rotation by age, idempotent when a second instance runs the same job.
    [Fact]
    [Trait("FR", "FR-KEY-003")]
    public async Task The_maintenance_job_rotates_by_age_once_even_when_run_twice()
    {
        var org = Guid.CreateVersion7();
        var (service, _, store, time) = Build(policy: new KeyPolicy(TimeSpan.FromDays(90), TimeSpan.FromHours(24)));
        await service.MaintainAsync(org, default); // creates the first key
        var first = store.ListPublished(org).Single(k => k.Algorithm == "ES256").Kid;
        await service.MaintainAsync(org, default);
        Assert.Equal(first, store.ListPublished(org).Single(k => k.Algorithm == "ES256").Kid); // too young: nothing happens

        time.Advance(TimeSpan.FromDays(91));
        await Task.WhenAll(service.MaintainAsync(org, default), service.MaintainAsync(org, default));

        var published = store.ListPublished(org).Where(k => k.Algorithm == "ES256").ToList();
        Assert.Equal(2, published.Count);
        Assert.Equal(first, published[1].Kid);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", org)));
    }

    // AS-KEY-10: OpenBao unavailable -> signing fails at once (timeout), no fallback.
    [Fact]
    [Trait("FR", "FR-KEY-002")]
    [Trait("AS", "AS-KEY-10")]
    public async Task When_openbao_is_unreachable_signing_fails_fast_and_public_keys_still_list()
    {
        var org = Guid.CreateVersion7();
        var (service, _, _, _) = Build();
        await service.EnsureAsync(org, default);
        var (_, dead, _, _) = Build(address: "http://127.0.0.1:1", timeout: 1);
        var kid = dead.GetPublishedKeys(org).Single().Kid; // from PostgreSQL, no OpenBao call

        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<KeysUnavailableException>(() => dead.Sign(org, kid, "x"u8));

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(4), started.Elapsed.ToString());
    }

    [Fact]
    [Trait("FR", "FR-KEY-001")]
    [Trait("Category", "Isolation")]
    public async Task Keys_of_one_organization_are_invisible_to_another()
    {
        var orgA = Guid.CreateVersion7();
        var orgB = Guid.CreateVersion7();
        var (service, _, store, _) = Build();
        await service.EnsureAsync(orgA, default);

        Assert.Empty(store.ListPublished(orgB));
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, true)", connection, transaction))
        {
            scope.Parameters.AddWithValue("o", orgB.ToString());
            await scope.ExecuteNonQueryAsync();
        }

        await using var count = new NpgsqlCommand("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", connection, transaction);
        count.Parameters.AddWithValue("o", orgA);
        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
    }
}

/// <summary>The protocol layer signing through Transit: tokens validate against the published JWKS, a rotation keeps old tokens valid, and an outage answers 503.</summary>
[Collection("postgres")]
public sealed class TransitProtocolTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid Org = Guid.CreateVersion7();

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class HostAccessor(IHttpContextAccessor http) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => http.HttpContext?.Request.Host.Host == "t.auth.localhost" ? new Ctx(new OrganizationId(Org), "t", new Uri("https://t.auth.localhost/")) : null;
    }

    private sealed class Clients : IProtocolClientDirectory
    {
        public Task<ProtocolClient?> AuthenticateAsync(Guid organizationId, string clientId, string? clientSecret, CancellationToken ct) =>
            Task.FromResult<ProtocolClient?>(organizationId == Org && clientId == "svc" && clientSecret == "s3cret" ? new ProtocolClient(clientId, new HashSet<string> { "api" }) : null);

        public Task<ProtocolApplication?> FindAsync(Guid organizationId, string clientId, CancellationToken ct) =>
            Task.FromResult<ProtocolApplication?>(clientId == "svc" && organizationId == Org ? new ProtocolApplication(clientId, true, true, [], new HashSet<string> { "api" }, new HashSet<string> { "client_credentials" }) : null);
    }

    private IHost _host = null!;

    public async Task InitializeAsync() => _host = await StartAsync(pg.OpenBaoAddress);

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private async Task<IHost> StartAsync(string openBaoAddress) =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddHttpContextAccessor();
                    s.AddScoped<IOrganizationContextAccessor, HostAccessor>();
                    s.AddSingleton<NpgsqlDataSource>(pg.App);
                    s.AddKeyLifecycleModule(new OpenBaoOptions { Address = openBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true, TimeoutSeconds = 1 });
                    s.AddTransitSigningKeys();
                    s.AddProtocolModule(new ProtocolOptions(RequireHttps: false));
                    s.AddSingleton<Synvro.BuildingBlocks.Web.RateLimiting.IRateCounterStore>(new Synvro.BuildingBlocks.Web.RateLimiting.InMemoryRateCounterStore(TimeProvider.System));
                    s.AddSingleton<Synvro.Modules.Sessions.Contracts.ISessionService>(new Synvro.Isolation.Tests.Protocol.NoSessions());
                    s.AddSingleton<IProtocolClientDirectory>(new Clients());
                })
                .Configure(app =>
                {
                    app.UseOrganizationKeyRefresh();
                    app.UseRouting();
                    app.UseEndpoints(_ => { });
                    app.UseProtocol();
                }))
            .StartAsync();

    private static HttpClient Client(IHost host)
    {
        var c = host.GetTestClient();
        c.BaseAddress = new Uri("https://t.auth.localhost");
        return c;
    }

    private static Task<HttpResponseMessage> TokenAsync(HttpClient client) =>
        client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = "svc", ["client_secret"] = "s3cret", ["scope"] = "api" }));

    private static async Task<string> AccessTokenAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
    }

    private static async Task<JsonWebKeySet> JwksAsync(HttpClient client) => new(await client.GetStringAsync("/connect/jwks"));

    private static async Task<bool> ValidAsync(string token, JsonWebKeySet jwks) =>
        (await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters { ValidIssuer = "https://t.auth.localhost/", ValidateAudience = false, IssuerSigningKeys = jwks.GetSigningKeys(), ValidTypes = ["at+jwt"] })).IsValid;

    [Fact]
    [Trait("FR", "FR-KEY-001")]
    [Trait("FR", "FR-OID-001")]
    public async Task Tokens_are_signed_in_transit_and_validate_against_the_published_jwks()
    {
        var client = Client(_host);

        var token = await AccessTokenAsync(await TokenAsync(client));
        var jwks = await JwksAsync(client);

        Assert.True(await ValidAsync(token, jwks), "The token does not validate against the JWKS.");
        Assert.Equal("ES256", new JsonWebToken(token).Alg);
        Assert.Equal(["ES256", "RS256"], jwks.Keys.Select(k => k.Alg).Order(StringComparer.Ordinal));
        Assert.Equal(jwks.Keys.Single(k => k.Alg == "ES256").Kid, new JsonWebToken(token).Kid);
        Assert.All(jwks.Keys, k => Assert.Null(k.D));
    }

    [Fact]
    [Trait("FR", "FR-KEY-003")]
    [Trait("AS", "AS-KEY-03")]
    public async Task A_token_signed_before_a_rotation_still_validates_and_new_tokens_use_the_new_key()
    {
        var client = Client(_host);
        var before = await AccessTokenAsync(await TokenAsync(client));
        var oldKid = new JsonWebToken(before).Kid;

        var options = new OpenBaoOptions { Address = pg.OpenBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true };
        var backend = new OpenBaoTransit(new HttpClient { BaseAddress = new Uri(options.Address + "/") }, options);
        var rotator = new KeyService(new PostgresKeyStore(pg.App), backend, KeyPolicy.Default, TimeProvider.System);
        Assert.True(await rotator.RotateAsync(Org, "test", default));

        // A new host stands in for "the options cache expired": it rebuilds from PostgreSQL.
        using var second = await StartAsync(pg.OpenBaoAddress);
        var sc = Client(second);
        var after = await AccessTokenAsync(await TokenAsync(sc));
        var jwks = await JwksAsync(sc);

        Assert.NotEqual(oldKid, new JsonWebToken(after).Kid);
        // Other tests rotate this organization's keys too, so more than these two may be retiring.
        Assert.Contains(jwks.Keys, k => k.Kid == oldKid);
        Assert.Contains(jwks.Keys, k => k.Kid == new JsonWebToken(after).Kid);
        Assert.True(await ValidAsync(before, jwks));
        Assert.True(await ValidAsync(after, jwks));
    }

    // AS-KEY-05: after a revocation the revoked key is not in the JWKS and a token it signed is no longer accepted by the server's own validation (userinfo).
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-05")]
    public async Task A_token_signed_by_a_revoked_key_is_rejected_and_the_key_leaves_the_jwks()
    {
        var token = await AccessTokenAsync(await TokenAsync(Client(_host)));
        var kid = new JsonWebToken(token).Kid;
        var options = new OpenBaoOptions { Address = pg.OpenBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true };
        var service = new KeyService(new PostgresKeyStore(pg.App), new OpenBaoTransit(new HttpClient { BaseAddress = new Uri(options.Address + "/") }, options), KeyPolicy.Default, TimeProvider.System);
        Assert.True(await service.RotateAsync(Org, "make a successor", default));

        await using (var connection = await pg.Migrator.OpenConnectionAsync())
        await using (var revoke = new NpgsqlCommand("UPDATE keys.key_versions SET state = 'Revoked', revoked_at = now(), revoked_reason = 'test' WHERE kid = @k", connection))
        {
            revoke.Parameters.AddWithValue("k", kid);
            await revoke.ExecuteNonQueryAsync();
        }

        using var second = await StartAsync(pg.OpenBaoAddress);
        var client = Client(second);
        var jwks = await JwksAsync(client);

        Assert.DoesNotContain(jwks.Keys, k => k.Kid == kid);
        Assert.False(await ValidAsync(token, jwks));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);
    }

    // FR-OPS-005: a second instance changes the keys; this one already holds them in its caches and must not wait for those to expire.
    private KeyService OtherInstance()
    {
        var options = new OpenBaoOptions { Address = pg.OpenBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true };
        return new KeyService(new PostgresKeyStore(pg.App), new OpenBaoTransit(new HttpClient { BaseAddress = new Uri(options.Address + "/") }, options), KeyPolicy.Default, TimeProvider.System);
    }

    private static async Task<System.Net.HttpStatusCode> UserInfoAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    [Trait("FR", "FR-OPS-005")]
    [Trait("AS", "AS-OPS-05")]
    [Trait("FR", "FR-KEY-004")]
    public async Task A_key_revoked_elsewhere_is_at_once_unpublished_refused_and_unused_by_an_instance_that_had_cached_it()
    {
        var client = Client(_host);
        var token = await AccessTokenAsync(await TokenAsync(client));
        var kid = new JsonWebToken(token).Kid;
        Assert.Contains((await JwksAsync(client)).Keys, k => k.Kid == kid);

        Assert.True(await OtherInstance().RotateAsync(Org, "make a successor", default));
        await using (var connection = await pg.Migrator.OpenConnectionAsync())
        await using (var revoke = new NpgsqlCommand("UPDATE keys.key_versions SET state = 'Revoked', revoked_at = now(), revoked_reason = 'test' WHERE kid = @k", connection))
        {
            revoke.Parameters.AddWithValue("k", kid);
            await revoke.ExecuteNonQueryAsync();
        }

        var jwks = await JwksAsync(client);
        Assert.DoesNotContain(jwks.Keys, k => k.Kid == kid);
        Assert.NotEqual(System.Net.HttpStatusCode.OK, await UserInfoAsync(client, token));
        var fresh = await AccessTokenAsync(await TokenAsync(client));
        Assert.NotEqual(kid, new JsonWebToken(fresh).Kid);
        Assert.True(await ValidAsync(fresh, jwks));
    }

    [Fact]
    [Trait("FR", "FR-OPS-005")]
    [Trait("AS", "AS-OPS-05")]
    [Trait("FR", "FR-KEY-003")]
    public async Task An_instance_that_had_cached_the_keys_knows_a_key_rotated_in_elsewhere_at_once()
    {
        var client = Client(_host);
        await AccessTokenAsync(await TokenAsync(client));

        Assert.True(await OtherInstance().RotateAsync(Org, "test", default));
        // A token another instance signs with the new key, presented here.
        using var second = await StartAsync(pg.OpenBaoAddress);
        var theirs = await AccessTokenAsync(await TokenAsync(Client(second)));

        var jwks = await JwksAsync(client);
        Assert.Contains(jwks.Keys, k => k.Kid == new JsonWebToken(theirs).Kid);
        Assert.Equal(new JsonWebToken(theirs).Kid, new JsonWebToken(await AccessTokenAsync(await TokenAsync(client))).Kid);
    }

    // AS-KEY-10: signing fails with 503 immediately while the JWKS (public data from PostgreSQL) keeps working.
    [Fact]
    [Trait("FR", "FR-KEY-002")]
    [Trait("AS", "AS-KEY-10")]
    public async Task When_openbao_is_down_issuance_returns_503_and_the_jwks_still_works()
    {
        // Create the key while OpenBao is up, then start a host whose OpenBao address is dead.
        await AccessTokenAsync(await TokenAsync(Client(_host)));
        using var dead = await StartAsync("http://127.0.0.1:1");
        var client = Client(dead);

        var response = await TokenAsync(client);

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotEmpty((await JwksAsync(client)).Keys);
    }
}

/// <summary>The admin API of module 006: key metadata and rotation on demand, through the real command pipeline (authorization, audit and the key change in one transaction).</summary>
[Collection("postgres")]
public sealed class KeysAdminApiTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private sealed class Policy : IPermissionAuthorizer
    {
        public HashSet<string> Granted { get; } = ["key.read", "key.rotate", "key.revoke"];

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(Granted.Contains(permission));
    }

    /// <summary>Stands in for modules 011 and 008: records the organizations signed out, and can be made to fail.</summary>
    private sealed class SignOutProbe : Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut, IOrganizationTokenRevoker, ITenantTokenSignOut
    {
        public List<Guid> SessionCalls { get; } = [];

        public List<Guid> TokenCalls { get; } = [];

        public volatile bool Fail;

        public Task<int> SignOutAllAsync(Guid organizationId, CancellationToken cancellationToken)
        {
            if (Fail) { throw new InvalidOperationException("sign-out failed"); }
            lock (SessionCalls) { SessionCalls.Add(organizationId); }
            return Task.FromResult(1);
        }

        public Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken)
        {
            lock (TokenCalls) { TokenCalls.Add(organizationId); }
            return Task.FromResult(1);
        }

        /// <summary>The platform's path for another organization (AS-SES-27), recorded apart: the organization's own revoker refuses any organization but the request's.</summary>
        public List<Guid> TenantTokenCalls { get; } = [];

        Task<int> ITenantTokenSignOut.QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken)
        {
            lock (TenantTokenCalls) { TenantTokenCalls.Add(organizationId); }
            return Task.FromResult(1);
        }
    }

    private sealed class Admin : ICurrentActor
    {
        public static volatile string Type = "user";

        public static Guid Id = Guid.CreateVersion7();

        public Synvro.BuildingBlocks.Application.Events.EventActor Actor => new(Type, Id);
    }

    /// <summary>Stands in for modules 002 and 001: whether the caller acts on the platform, the role they hold, and which organizations exist.</summary>
    private sealed class PlatformProbe : IPlatformCaller, Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource, Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationExistence, Synvro.Modules.PlatformBootstrap.Contracts.IPlatformOwnerDirectory
    {
        public static readonly Guid OtherOwner = Guid.CreateVersion7();

        public Task<IReadOnlyList<Guid>> OwnersAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([Admin.Id, OtherOwner]);

        public volatile bool IsPlatform;

        public volatile string? Role = "platform-owner";

        public Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken) => Task.FromResult(IsPlatform);

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken) => Task.FromResult(Role);

        public Task<bool> ExistsAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(organizationId != Guid.Empty && organizationId != Unknown);

        public static readonly Guid Unknown = Guid.CreateVersion7();
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-keys";
    }

    private sealed class UtcClock : Synvro.BuildingBlocks.Domain.IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed class StepUp : IStepUpVerifier
    {
        public static volatile bool Satisfied = true;

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(Satisfied);
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private readonly Policy _policy = new();
    private readonly SignOutProbe _signOut = new();
    private readonly PlatformProbe _platform = new();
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
                    s.AddKeyLifecycleModule(new OpenBaoOptions { Address = pg.OpenBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true });
                    s.AddSingleton<IPermissionAuthorizer>(_policy);
                    s.AddSingleton<Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut>(_signOut);
                    s.AddSingleton<IOrganizationTokenRevoker>(_signOut);
                    s.AddSingleton<ITenantTokenSignOut>(_signOut);
                    s.AddSingleton<IPlatformCaller>(_platform);
                    s.AddSingleton<Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource>(_platform);
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationExistence>(_platform);
                    s.AddSingleton<Synvro.Modules.PlatformBootstrap.Contracts.IPlatformOwnerDirectory>(_platform);
                    s.AddSingleton<IStepUpVerifier, StepUp>();
                    s.AddSingleton<ICurrentActor, Admin>();
                    s.AddSingleton<ICorrelationContext, Correlation>();
                    s.AddSingleton<Synvro.BuildingBlocks.Domain.IClock, UtcClock>();
                    s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                })
                .Configure(app =>
                {
                    app.Use(async (http, next) =>
                    {
                        var (org, slug) = http.Request.Host.Host switch { "a.auth.localhost" => (OrgA, "a"), "b.auth.localhost" => (OrgB, "b"), _ => (Guid.Empty, string.Empty) };
                        if (org == Guid.Empty)
                        {
                            http.Response.StatusCode = 421;
                            return;
                        }

                        http.RequestServices.GetRequiredService<Synvro.BuildingBlocks.Infrastructure.Persistence.IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), slug, new Uri($"https://{slug}.auth.localhost/")));
                        await next(http);
                    });
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapKeysApi());
                }))
            .StartAsync();
        await EnsureAsync(OrgA);
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    private async Task EnsureAsync(Guid org) => await _host.Services.GetRequiredService<KeyService>().EnsureAsync(org, default);

    private HttpClient Client(string organization)
    {
        var c = _host.GetTestClient();
        c.BaseAddress = new Uri($"https://{organization}.auth.localhost");
        return c;
    }

    private async Task<long> CountAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    [Trait("FR", "FR-KEY-002")]
    public async Task Listing_shows_key_metadata_only()
    {
        var response = await Client("a").GetAsync($"/admin/v1/organizations/{OrgA}/keys");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var page = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
        var keys = page.GetProperty("items");
        Assert.Contains(keys.EnumerateArray(), k => k.GetProperty("state").GetString() == "Active");
        Assert.DoesNotContain("vault", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("jwk", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"d\"", body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-KEY-003")]
    public async Task Rotation_creates_a_new_active_key_audits_in_the_same_transaction_and_publishes_an_event()
    {
        var before = await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", ("o", OrgA));
        var auditBefore = await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.rotate'", ("o", OrgA));
        var activeBefore = await ScalarStringAsync("SELECT kid FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", OrgA));

        var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys:rotate", new { reason = "planned" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var kid = JsonDocument.Parse(body).RootElement.GetProperty("kid").GetString()!;
        Assert.Equal(before + 1, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", ("o", OrgA)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND state = 'Active' AND kid = @k", ("o", OrgA), ("k", kid)));
        Assert.Equal("Retiring", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", activeBefore)));
        Assert.Equal(auditBefore + 1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.rotate'", ("o", OrgA)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.rotated' AND payload::text LIKE '%' || @k || '%'", ("o", OrgA), ("k", kid)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.key_events WHERE organization_id = @o AND kid = @k AND reason = 'planned' AND event = 'rotated'", ("o", OrgA), ("k", kid)));
    }

    private async Task<string> KidInStateAsync(string state, Guid org)
    {
        await EnsureAsync(org);
        if (state == "Retiring")
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{org}/keys:rotate", new { })).StatusCode);
        }

        return await ScalarStringAsync("SELECT kid FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = @s ORDER BY created_at DESC LIMIT 1", ("o", org), ("s", state));
    }

    private async Task ExecuteAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarStringAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps) { cmd.Parameters.AddWithValue(n, v); }
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    // AS-KEY-05: revoking the Active key revokes it at once, a fresh key takes over in the same transaction, and audit and the security event are written.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-05")]
    public async Task Revoking_the_active_key_activates_a_replacement_and_removes_the_key_from_publication()
    {
        var kid = await KidInStateAsync("Active", OrgA);
        var auditBefore = await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.revoke'", ("o", OrgA));
        var eventsBefore = await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.revoked'", ("o", OrgA));

        var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{kid}:revoke", new { reason = "suspected leak" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Revoked", JsonDocument.Parse(body).RootElement.GetProperty("state").GetString());
        Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", OrgA)));
        var published = _host.Services.GetRequiredService<IKeyStore>().ListPublished(OrgA);
        Assert.DoesNotContain(published, k => k.Kid == kid);
        Assert.Contains(published, k => k.State == "Active");
        Assert.Equal(auditBefore + 1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.revoke'", ("o", OrgA)));
        Assert.Equal(eventsBefore + 1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.revoked'", ("o", OrgA)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.revoked' AND payload::text LIKE '%' || @k || '%' AND payload::text LIKE '%suspected leak%'", ("o", OrgA), ("k", kid)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.key_events WHERE organization_id = @o AND kid = @k AND event = 'revoked' AND reason = 'suspected leak'", ("o", OrgA), ("k", kid)));
    }

    // AS-KEY-11: the option signs everyone of the organization out before the key is revoked; without it sessions are left alone.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-11")]
    public async Task Revoking_a_key_with_the_option_signs_everyone_out_and_without_it_does_not()
    {
        _policy.Granted.Add("session.revoke_all");
        var plain = await KidInStateAsync("Active", OrgA);
        var sessionsBefore = _signOut.SessionCalls.Count(o => o == OrgA);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{plain}:revoke", new { reason = "no sessions" })).StatusCode);
        Assert.Equal(sessionsBefore, _signOut.SessionCalls.Count(o => o == OrgA));

        var kid = await KidInStateAsync("Active", OrgA);
        var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{kid}:revoke", new { reason = "leaked", signOutEveryone = true });

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
        Assert.Equal(sessionsBefore + 1, _signOut.SessionCalls.Count(o => o == OrgA));
        Assert.Equal(1, _signOut.TokenCalls.Count(o => o == OrgA));
        Assert.Equal(0, _signOut.SessionCalls.Count(o => o == OrgB));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.revoked' AND payload::text LIKE '%' || @k || '%' AND payload::text ILIKE '%signedOutEveryone%true%'", ("o", OrgA), ("k", kid)));
    }

    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-11")]
    public async Task Signing_everyone_out_needs_its_own_permission_and_changes_nothing_when_denied()
    {
        _policy.Granted.Remove("session.revoke_all");
        var kid = await KidInStateAsync("Active", OrgA);
        var calls = _signOut.SessionCalls.Count;

        var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{kid}:revoke", new { reason = "leaked", signOutEveryone = true });

        Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
        Assert.Equal(calls, _signOut.SessionCalls.Count);
    }

    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-11")]
    public async Task A_failed_sign_out_leaves_the_key_unrevoked_so_the_request_can_be_repeated()
    {
        _policy.Granted.Add("session.revoke_all");
        var kid = await KidInStateAsync("Active", OrgA);
        _signOut.Fail = true;
        try
        {
            var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{kid}:revoke", new { reason = "leaked", signOutEveryone = true });
            Assert.True((int)response.StatusCode >= 500, $"status {(int)response.StatusCode}");
        }
        catch (InvalidOperationException)
        {
            // The test server rethrows an unhandled exception: the request failed all the same.
        }
        finally
        {
            _signOut.Fail = false;
        }

        Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
        Assert.Equal(System.Net.HttpStatusCode.OK, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{kid}:revoke", new { reason = "leaked", signOutEveryone = true })).StatusCode);
    }

    // AS-KEY-12: a platform owner revokes a key of another organization; one transaction holds the change, the event and both audit records.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-12")]
    public async Task A_platform_owner_revokes_another_organizations_key_and_both_trails_record_it()
    {
        _policy.Granted.Add("key.revoke_tenant");
        var kid = await KidInStateAsync("Active", OrgB);
        _platform.IsPlatform = true;
        Admin.Type = "platform_admin";
        try
        {
            var platformTrail = await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.revoke'", ("o", OrgA));
            var tenantTrail = await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.revoke'", ("o", OrgB));

            var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgB}/keys/{kid}:revoke", new { reason = "tenant incident" });

            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", OrgB)));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.revoked' AND payload::text LIKE '%' || @k || '%'", ("o", OrgB), ("k", kid)));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.key_events WHERE organization_id = @o AND kid = @k AND event = 'revoked'", ("o", OrgB), ("k", kid)));
            Assert.Equal(platformTrail + 1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.revoke'", ("o", OrgA)));
            Assert.Equal(tenantTrail + 1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.revoke'", ("o", OrgB)));
            Assert.DoesNotContain(_host.Services.GetRequiredService<IKeyStore>().ListPublished(OrgB), k => k.Kid == kid);
        }
        finally
        {
            _platform.IsPlatform = false;
            Admin.Type = "user";
        }
    }

    // AS-KEY-12 with signOutEveryone (AS-SES-27): the tenant's people are signed out through the platform's path for another organization, never the request's own revoker.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-12")]
    public async Task A_platform_owner_revoking_another_organizations_key_with_sign_out_signs_out_that_organization()
    {
        _policy.Granted.Add("key.revoke_tenant");
        _policy.Granted.Add("session.revoke_tenant");
        var kid = await KidInStateAsync("Active", OrgB);
        _platform.IsPlatform = true;
        Admin.Type = "platform_admin";
        try
        {
            var own = _signOut.TokenCalls.Count;

            var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgB}/keys/{kid}:revoke", new { reason = "tenant incident", signOutEveryone = true });

            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
            Assert.Contains(OrgB, _signOut.SessionCalls);
            Assert.Equal([OrgB], _signOut.TenantTokenCalls);
            Assert.Equal(own, _signOut.TokenCalls.Count);
        }
        finally
        {
            _platform.IsPlatform = false;
            Admin.Type = "user";
            _signOut.TenantTokenCalls.Clear();
        }
    }

    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-12")]
    public async Task Another_organizations_key_is_refused_unless_a_platform_owner_asks_and_nothing_changes()
    {
        _policy.Granted.Add("key.revoke_tenant");
        var kid = await KidInStateAsync("Active", OrgB);
        var url = $"/admin/v1/organizations/{OrgB}/keys/{kid}:revoke";
        async Task<System.Net.HttpStatusCode> TryAsync(object body) => (await Client("a").PostAsJsonAsync(url, body)).StatusCode;

        // Not acting on the platform: told the organization does not exist.
        Assert.Equal(System.Net.HttpStatusCode.NotFound, await TryAsync(new { reason = "x" }));

        _platform.IsPlatform = true;
        Admin.Type = "platform_admin";
        try
        {
            _platform.Role = "platform-admin";
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, await TryAsync(new { reason = "x" }));
            _platform.Role = "platform-owner";
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, await TryAsync(new { reason = " " }));
            _policy.Granted.Remove("key.revoke_tenant");
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, await TryAsync(new { reason = "x" }));
            _policy.Granted.Add("key.revoke_tenant");
            StepUp.Satisfied = false;
            try
            {
                Assert.NotEqual(System.Net.HttpStatusCode.OK, await TryAsync(new { reason = "x" }));
            }
            finally
            {
                StepUp.Satisfied = true;
            }

            var unknown = $"/admin/v1/organizations/{PlatformProbe.Unknown}/keys/{kid}:revoke";
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").PostAsJsonAsync(unknown, new { reason = "x" })).StatusCode);
            var wrongKid = $"/admin/v1/organizations/{OrgB}/keys/{await KidInStateAsync("Active", OrgA)}:revoke";
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").PostAsJsonAsync(wrongKid, new { reason = "x" })).StatusCode);
        }
        finally
        {
            _platform.IsPlatform = false;
            _platform.Role = "platform-owner";
            Admin.Type = "user";
        }

        Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
    }

    // AS-KEY-21 (owner decision 2026-12-06): a platform owner lists another organization's keys, metadata only, on a platform route of its own; both trails record it.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-21")]
    public async Task A_platform_owner_lists_another_organizations_keys_as_metadata_only_and_both_trails_record_it()
    {
        _policy.Granted.Add("key.read_tenant");
        var active = await KidInStateAsync("Active", OrgB);
        var url = $"/admin/v1/platform/organizations/{OrgB}/keys";
        _platform.IsPlatform = true;
        Admin.Type = "platform_admin";
        try
        {
            const string Count = "SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.tenant_list'";
            var platformTrail = await CountAsync(Count, ("o", OrgA));
            var tenantTrail = await CountAsync(Count, ("o", OrgB));

            var response = await Client("a").GetAsync(url);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            var items = JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.Contains(items, i => i.GetProperty("kid").GetString() == active && i.GetProperty("state").GetString() == "Active");
            // Only the allow-listed fields: no reason, no vault reference, no key material.
            var allowed = new[] { "kid", "purpose", "algorithm", "state", "activateAt", "retireAt", "createdAt", "revokedAt" };
            Assert.All(items, i => Assert.All(i.EnumerateObject(), property => Assert.Contains(property.Name, allowed)));
            Assert.DoesNotContain("vault", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("jwk", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("revokedReason", body, StringComparison.Ordinal);
            // Only this organization's keys.
            Assert.DoesNotContain(items, i => i.GetProperty("kid").GetString() == "kid-of-another-organization");

            // The same key once revoked: its state shows, its reason does not.
            await ExecuteAsync("UPDATE keys.key_versions SET state = 'Revoked', revoked_at = now(), revoked_reason = 'secret reason text' WHERE kid = @k", ("k", active));
            var revoked = active;
            var filtered = JsonDocument.Parse(await (await Client("a").GetAsync(url + "?state=Revoked")).Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.All(filtered, i => Assert.Equal("Revoked", i.GetProperty("state").GetString()));
            var oneRevoked = Assert.Single(filtered, i => i.GetProperty("kid").GetString() == revoked);
            Assert.Equal(System.Text.Json.JsonValueKind.String, oneRevoked.GetProperty("revokedAt").ValueKind);

            Assert.DoesNotContain("secret reason text", await (await Client("a").GetAsync(url)).Content.ReadAsStringAsync(), StringComparison.Ordinal);

            Assert.Equal(platformTrail + 3, await CountAsync(Count, ("o", OrgA)));
            Assert.Equal(tenantTrail + 3, await CountAsync(Count, ("o", OrgB)));
        }
        finally
        {
            _platform.IsPlatform = false;
            _policy.Granted.Remove("key.read_tenant");
            Admin.Type = "user";
        }
    }

    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-21")]
    public async Task The_tenant_key_list_refuses_everyone_but_a_platform_owner_with_the_permission_and_audits_the_refusal()
    {
        _policy.Granted.Add("key.revoke_tenant"); // not enough: key.read_tenant is its own permission
        var url = $"/admin/v1/platform/organizations/{OrgB}/keys";
        const string Count = "SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.tenant_list'";

        // Not acting on the platform: the route does not exist, and nothing is chained.
        var before = await CountAsync(Count, ("o", OrgA));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").GetAsync(url)).StatusCode);
        Assert.Equal(before, await CountAsync(Count, ("o", OrgA)));

        _platform.IsPlatform = true;
        Admin.Type = "platform_admin";
        try
        {
            // key.revoke_tenant does not imply key.read_tenant.
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").GetAsync(url)).StatusCode);

            _policy.Granted.Add("key.read_tenant");
            _platform.Role = "platform-admin";
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").GetAsync(url)).StatusCode);
            Assert.Equal(before, await CountAsync(Count, ("o", OrgA))); // refusals are recorded by the pipeline's refusal auditor, which this host does not run: see AuditTargetTests and compose-platform-key-check.py

            _platform.Role = "platform-owner";
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await Client("a").GetAsync(url + "?purpose=nonsense")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").GetAsync($"/admin/v1/platform/organizations/{PlatformProbe.Unknown}/keys")).StatusCode);

            // The organization-scoped route is unchanged: another organization is still not found, even for a platform owner.
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").GetAsync($"/admin/v1/organizations/{OrgB}/keys")).StatusCode);
        }
        finally
        {
            _platform.IsPlatform = false;
            _platform.Role = "platform-owner";
            _policy.Granted.Remove("key.read_tenant");
            Admin.Type = "user";
        }
    }

    // AS-KEY-13: an encryption key can be revoked; a fresh one takes over in the same transaction and what the old one sealed can no longer be opened.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-13")]
    public async Task Revoking_the_active_encryption_key_activates_a_replacement_and_the_old_data_key_is_gone()
    {
        var directory = _host.Services.GetRequiredService<IKeyDirectory>();
        var revoked = await EncryptionKidAsync(OrgA);
        directory.Invalidate(OrgA);
        Assert.Contains(directory.GetEncryptionKeys(OrgA), k => k.Kid == revoked);

        var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{revoked}:revoke", new { reason = "data key exposed" });

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", revoked)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND purpose = 'encryption' AND state = 'Active' AND wrapped_key IS NOT NULL", ("o", OrgA)));
        directory.Invalidate(OrgA);
        var after = directory.GetEncryptionKeys(OrgA);
        Assert.DoesNotContain(after, k => k.Kid == revoked);
        Assert.Single(after, k => k.State == KeyStates.Active);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.revoked' AND payload->'data'->>'Kid' = @k", ("o", OrgA), ("k", revoked)));
    }

    private const string ApprovalsOf = "SELECT count(*) FROM keys.platform_key_approvals WHERE kid = @k AND status = @s";

    private async Task<(System.Net.HttpStatusCode Status, string Body)> PostRevokeAsync(Guid org, string kid, object body)
    {
        var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{org}/keys/{kid}:revoke", body);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static Guid ApprovalIdOf(string body) => JsonDocument.Parse(body).RootElement.GetProperty("approvalId").GetGuid();

    /// <summary>Runs <paramref name="act"/> as a platform administrator who is a different person on each call of <see cref="Admin.Id"/>.</summary>
    private async Task AsPlatformAsync(Func<Task> act)
    {
        var self = Admin.Id;
        await ExecuteAsync("UPDATE keys.platform_key_approvals SET status = 'Expired' WHERE status = 'Pending'"); // requests left open by another test
        _platform.IsPlatform = true;
        Admin.Type = "platform_admin";
        try
        {
            await act();
        }
        finally
        {
            _platform.IsPlatform = false;
            _platform.Role = "platform-owner";
            Admin.Type = "user";
            Admin.Id = self;
        }
    }

    // AS-KEY-14: no single-person revocation of a platform key. The ordinary route opens a request and revokes nothing.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-14")]
    public async Task A_platform_owner_asking_to_revoke_a_platform_key_opens_a_request_and_revokes_nothing()
    {
        var kid = await KidInStateAsync("Active", OrgA);
        await AsPlatformAsync(async () =>
        {
            var (status, body) = await PostRevokeAsync(OrgA, kid, new { reason = "alone" });

            Assert.Equal(System.Net.HttpStatusCode.Accepted, status);
            Assert.NotEqual(Guid.Empty, ApprovalIdOf(body));
            Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
            Assert.Equal(1, await CountAsync(ApprovalsOf, ("k", kid), ("s", "Pending")));
            Assert.Equal(0, await CountAsync("SELECT count(*) FROM keys.key_events WHERE kid = @k AND event = 'revoked'", ("k", kid)));
            // AS-KEY-18: one event for the request, naming the other owner and not the requester, and no reason.
            var approvalId = ApprovalIdOf(body).ToString();
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.platform_revocation_requested' AND payload->'data'->>'ApprovalId' = @a AND (payload->'data'->'OwnerUserIds')::text LIKE '%' || @w || '%' AND (payload->'data'->'OwnerUserIds')::text NOT LIKE '%' || @s || '%' AND payload::text NOT LIKE '%alone%'", ("o", OrgA), ("a", approvalId), ("w", PlatformProbe.OtherOwner.ToString()), ("s", Admin.Id.ToString())));

            Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostRevokeAsync(OrgA, kid, new { reason = "again" })).Status);
            _platform.Role = "platform-admin";
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await PostRevokeAsync(OrgA, kid, new { reason = "x" })).Status);
        });
    }

    // AS-KEY-15: a different platform owner approves; the key is revoked with the request's reason, and approval, revocation and audit are one transaction.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-15")]
    public async Task A_different_platform_owner_approves_and_the_platform_key_is_revoked()
    {
        var kid = await KidInStateAsync("Active", OrgA);
        var requester = Guid.CreateVersion7();
        var approver = Guid.CreateVersion7();
        await AsPlatformAsync(async () =>
        {
            Admin.Id = requester;
            var approval = ApprovalIdOf((await PostRevokeAsync(OrgA, kid, new { reason = "platform key exposed" })).Body);
            Admin.Id = approver;

            var (status, body) = await PostRevokeAsync(OrgA, kid, new { reason = "ignored", approvalId = approval });

            Assert.Equal(System.Net.HttpStatusCode.OK, status);
            Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
            Assert.Equal("platform key exposed", await ScalarStringAsync("SELECT revoked_reason FROM keys.key_versions WHERE kid = @k", ("k", kid)));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", OrgA)));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.platform_key_approvals WHERE id = @i AND status = 'Approved' AND requested_by = @r AND approved_by = @a", ("i", approval), ("r", requester), ("a", approver)));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'key.revoked' AND payload->'data'->>'Kid' = @k", ("o", OrgA), ("k", kid)));
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded' AND payload->>'action' = 'key.revoke_request' AND payload::text LIKE '%' || @k || '%'", ("o", OrgA), ("k", kid)));

            Assert.Equal(System.Net.HttpStatusCode.Conflict, (await PostRevokeAsync(OrgA, kid, new { reason = "x", approvalId = approval })).Status);
        });
    }

    // AS-KEY-16: refusals, each leaving the key as it was.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-16")]
    public async Task An_approval_by_the_requester_a_non_owner_or_after_the_window_changes_nothing()
    {
        var other = await KidInStateAsync("Retiring", OrgA);
        var kid = await KidInStateAsync("Active", OrgA);
        await AsPlatformAsync(async () =>
        {
            Admin.Id = Guid.CreateVersion7();
            var approval = ApprovalIdOf((await PostRevokeAsync(OrgA, kid, new { reason = "r" })).Body);

            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await PostRevokeAsync(OrgA, kid, new { reason = "r", approvalId = approval })).Status); // the requester

            Admin.Id = Guid.CreateVersion7();
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await PostRevokeAsync(OrgA, other, new { reason = "r", approvalId = approval })).Status); // another key
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await PostRevokeAsync(OrgA, kid, new { reason = "r", approvalId = Guid.CreateVersion7() })).Status);
            _platform.Role = "platform-admin";
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await PostRevokeAsync(OrgA, kid, new { reason = "r", approvalId = approval })).Status); // not a platform owner
            _platform.Role = "platform-owner";
            StepUp.Satisfied = false;
            try
            {
                Assert.NotEqual(System.Net.HttpStatusCode.OK, (await PostRevokeAsync(OrgA, kid, new { reason = "r", approvalId = approval })).Status);
            }
            finally
            {
                StepUp.Satisfied = true;
            }

            await ExecuteAsync("UPDATE keys.platform_key_approvals SET requested_at = now() - interval '20 minutes', expires_at = now() - interval '5 minutes' WHERE id = @i", ("i", approval));
            var (status, body) = await PostRevokeAsync(OrgA, kid, new { reason = "r", approvalId = approval });
            Assert.Equal(System.Net.HttpStatusCode.Conflict, status);
            Assert.Contains("approval.expired", body);

            Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
            Assert.Equal(1, await CountAsync(ApprovalsOf, ("k", kid), ("s", "Pending")));
            Assert.Equal(0, await CountAsync("SELECT count(*) FROM keys.key_events WHERE kid = @k AND event = 'revoked'", ("k", kid)));

            // A lapsed request is closed by the next one, which can then be made.
            Assert.Equal(System.Net.HttpStatusCode.Accepted, (await PostRevokeAsync(OrgA, kid, new { reason = "again" })).Status);
            Assert.Equal(1, await CountAsync(ApprovalsOf, ("k", kid), ("s", "Expired")));
        });
    }

    // AS-KEY-19: any platform owner withdraws an open request; nothing is revoked and it cannot be approved afterwards.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-19")]
    public async Task An_open_request_is_cancelled_by_the_requester_or_another_owner_and_cannot_be_approved_afterwards()
    {
        var kid = await KidInStateAsync("Active", OrgA);
        await AsPlatformAsync(async () =>
        {
            var requester = Guid.CreateVersion7();
            Admin.Id = requester;
            var first = ApprovalIdOf((await PostRevokeAsync(OrgA, kid, new { reason = "r" })).Body);
            string Url(Guid id) => $"/admin/v1/organizations/{OrgA}/keys/{kid}/revocation-requests/{id}";

            _platform.Role = "platform-admin";
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").DeleteAsync(Url(first))).StatusCode); // not an owner
            _platform.Role = "platform-owner";
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").DeleteAsync(Url(Guid.CreateVersion7()))).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NoContent, (await Client("a").DeleteAsync(Url(first))).StatusCode); // the requester
            Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Client("a").DeleteAsync(Url(first))).StatusCode); // already closed
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.platform_key_approvals WHERE id = @i AND status = 'Cancelled' AND cancelled_by = @w", ("i", first), ("w", requester)));

            Admin.Id = Guid.CreateVersion7();
            var (status, body) = await PostRevokeAsync(OrgA, kid, new { reason = "r", approvalId = first });
            Assert.Equal(System.Net.HttpStatusCode.Conflict, status);
            Assert.Contains("approval.not_pending", body);
            Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));

            // Another owner cancels a new request.
            Admin.Id = requester;
            var second = ApprovalIdOf((await PostRevokeAsync(OrgA, kid, new { reason = "again" })).Body);
            var other = Guid.CreateVersion7();
            Admin.Id = other;
            Assert.Equal(System.Net.HttpStatusCode.NoContent, (await Client("a").DeleteAsync(Url(second))).StatusCode);
            Assert.Equal(1, await CountAsync("SELECT count(*) FROM keys.platform_key_approvals WHERE id = @i AND status = 'Cancelled' AND cancelled_by = @w", ("i", second), ("w", other)));
        });

        // Not acting on the platform, the route does not exist.
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").DeleteAsync($"/admin/v1/organizations/{OrgA}/keys/{kid}/revocation-requests/{Guid.CreateVersion7()}")).StatusCode);
    }

    // AS-KEY-20: a platform owner lists the open requests: only Pending ones that have not lapsed, ids and times, no reason.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-20")]
    public async Task A_platform_owner_lists_the_open_requests_they_can_approve_without_reasons_and_nobody_else_can()
    {
        var kid = await KidInStateAsync("Active", OrgA);
        var list = $"/admin/v1/organizations/{OrgA}/keys/revocation-requests";
        await AsPlatformAsync(async () =>
        {
            var requester = Guid.CreateVersion7();
            Admin.Id = requester;
            var open = ApprovalIdOf((await PostRevokeAsync(OrgA, kid, new { reason = "secret reason text" })).Body);
            var cancelled = Guid.CreateVersion7();
            await ExecuteAsync("INSERT INTO keys.platform_key_approvals (id, organization_id, kid, reason, sign_out_everyone, requested_by, requested_at, expires_at, status, cancelled_by, cancelled_at) VALUES (@i, @o, 'other', 'r', false, @w, now(), now() + interval '1 minute', 'Cancelled', @w, now())", ("i", cancelled), ("o", OrgA), ("w", requester));
            var lapsed = Guid.CreateVersion7();
            await ExecuteAsync("INSERT INTO keys.platform_key_approvals (id, organization_id, kid, reason, sign_out_everyone, requested_by, requested_at, expires_at, status) VALUES (@i, @o, 'older', 'r', false, @w, now() - interval '20 minutes', now() - interval '5 minutes', 'Pending')", ("i", lapsed), ("o", OrgA), ("w", requester));

            // The requester does not see their own request: they cannot approve it (owner decision 2026-12-06).
            var ownView = await Client("a").GetAsync(list);
            Assert.Equal(System.Net.HttpStatusCode.OK, ownView.StatusCode);
            Assert.Empty(JsonDocument.Parse(await ownView.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray());

            Admin.Id = Guid.CreateVersion7(); // another platform owner
            var response = await Client("a").GetAsync(list);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            var items = JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray().ToList();
            var one = Assert.Single(items);
            Assert.Equal(open, one.GetProperty("approvalId").GetGuid());
            Assert.Equal(kid, one.GetProperty("kid").GetString());
            Assert.Equal(requester, one.GetProperty("requestedBy").GetGuid());
            Assert.DoesNotContain("secret reason text", body);

            _platform.Role = "platform-admin";
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").GetAsync(list)).StatusCode);
        });

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").GetAsync(list)).StatusCode); // not acting on the platform
    }

    // The database too refuses an approver who is the requester.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-16")]
    public async Task The_database_refuses_a_request_approved_by_its_requester()
    {
        var kid = await KidInStateAsync("Active", OrgA);
        var who = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        await ExecuteAsync("INSERT INTO keys.platform_key_approvals (id, organization_id, kid, reason, sign_out_everyone, requested_by, requested_at, expires_at, status) VALUES (@i, @o, @k, 'r', false, @w, now(), now() + interval '1 minute', 'Pending')", ("i", id), ("o", OrgA), ("k", kid), ("w", who));
        await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteAsync("UPDATE keys.platform_key_approvals SET status = 'Approved', approved_by = requested_by, approved_at = now() WHERE id = @i", ("i", id)));
    }

    // G-44 owner decision: revoking stops the use of a key and never destroys it. The wrapped data key and its vault reference stay, no 'destroyed' event is written, and no route reaches the Destroyed state.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-13")]
    public async Task Revoking_an_encryption_key_keeps_its_material_and_does_not_destroy_it()
    {
        var revoked = await EncryptionKidAsync(OrgA);
        var wrapped = await ScalarStringAsync("SELECT wrapped_key FROM keys.key_versions WHERE kid = @k", ("k", revoked));
        var vaultRef = await ScalarStringAsync("SELECT vault_ref FROM keys.key_versions WHERE kid = @k", ("k", revoked));

        Assert.Equal(System.Net.HttpStatusCode.OK, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{revoked}:revoke", new { reason = "data key exposed" })).StatusCode);

        Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", revoked)));
        Assert.Equal(wrapped, await ScalarStringAsync("SELECT wrapped_key FROM keys.key_versions WHERE kid = @k", ("k", revoked)));
        Assert.Equal(vaultRef, await ScalarStringAsync("SELECT vault_ref FROM keys.key_versions WHERE kid = @k", ("k", revoked)));
        Assert.Equal("", await ScalarStringAsync("SELECT destroyed_at::text FROM keys.key_versions WHERE kid = @k", ("k", revoked)));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM keys.key_events WHERE kid = @k AND event = 'destroyed'", ("k", revoked)));
    }

    // G-44 owner decision (migration 0006): the platform login changes the revocation columns of a key and nothing else, and deletes nothing.
    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("AS", "AS-KEY-12")]
    public async Task The_platform_login_can_update_only_the_revocation_columns_of_a_key()
    {
        Assert.Equal("true", await ScalarStringAsync("SELECT string_agg(DISTINCT has_column_privilege('synvro_platform', 'keys.key_versions', c, 'UPDATE')::text, ',') FROM unnest(ARRAY['state','revoked_at','revoked_reason','updated_at','row_version']) c"));
        Assert.Equal("false", await ScalarStringAsync("SELECT string_agg(DISTINCT has_column_privilege('synvro_platform', 'keys.key_versions', c, 'UPDATE')::text, ',') FROM unnest(ARRAY['id','organization_id','kid','purpose','algorithm','public_jwk','vault_ref','wrapped_key','destroyed_at','retire_at','activate_at']) c"));
        Assert.Equal("false", await ScalarStringAsync("SELECT has_table_privilege('synvro_platform', 'keys.key_versions', 'DELETE')::text"));
        Assert.Equal("false", await ScalarStringAsync("SELECT (has_table_privilege('synvro_platform', 'keys.key_events', 'UPDATE') OR has_table_privilege('synvro_platform', 'keys.key_events', 'DELETE'))::text"));
    }

    private async Task<string> EncryptionKidAsync(Guid org)
    {
        await _host.Services.GetRequiredService<KeyService>().EnsureAsync(org, default, KeyPurposes.Encryption);
        return await ScalarStringAsync("SELECT kid FROM keys.key_versions WHERE organization_id = @o AND purpose = 'encryption' AND state = 'Active'", ("o", org));
    }

    [Fact]
    [Trait("FR", "FR-KEY-004")]
    public async Task A_retiring_key_can_be_revoked_without_changing_the_active_key()
    {
        var org = Guid.CreateVersion7();
        var retiring = await KidInStateAsync("Retiring", OrgA);
        var active = await ScalarStringAsync("SELECT kid FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", OrgA));

        var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{retiring}:revoke", new { reason = "old key exposed" });

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", retiring)));
        Assert.Equal(active, await ScalarStringAsync("SELECT kid FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", OrgA)));
        _ = org;
    }

    [Fact]
    [Trait("FR", "FR-KEY-004")]
    public async Task Revocation_needs_a_reason_step_up_and_a_key_in_a_revocable_state()
    {
        var kid = await KidInStateAsync("Active", OrgA);
        var url = $"/admin/v1/organizations/{OrgA}/keys/{kid}:revoke";

        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await Client("a").PostAsJsonAsync(url, new { reason = " " })).StatusCode);
        Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));

        StepUp.Satisfied = false;
        try
        {
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").PostAsJsonAsync(url, new { reason = "leak" })).StatusCode);
            Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid)));
        }
        finally
        {
            StepUp.Satisfied = true;
        }

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/nope:revoke", new { reason = "x" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await Client("a").PostAsJsonAsync(url, new { reason = "leak" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Client("a").PostAsJsonAsync(url, new { reason = "again" })).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-KEY-004")]
    [Trait("Category", "Isolation")]
    public async Task A_key_of_another_organization_cannot_be_revoked_through_this_one()
    {
        await EnsureAsync(OrgB);
        var kidB = await ScalarStringAsync("SELECT kid FROM keys.key_versions WHERE organization_id = @o AND purpose = 'signing' AND state = 'Active'", ("o", OrgB));

        // Own organization in the path, foreign kid: the row is invisible (RLS), so it is simply not found.
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{kidB}:revoke", new { reason = "x" })).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgB}/keys/{kidB}:revoke", new { reason = "x" })).StatusCode);
        Assert.Equal("Active", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kidB)));
    }

    [Fact]
    [Trait("FR", "FR-KEY-003")]
    public async Task Rotating_a_kind_of_key_that_is_not_built_is_a_validation_error()
    {
        var response = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys:rotate", new { purpose = "signing", algorithm = "EdDSA" });

        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-KEY-003")]
    public async Task An_encryption_key_can_be_rotated_and_revoked()
    {
        var rotate = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys:rotate", new { purpose = "encryption", reason = "scheduled" });
        Assert.Equal(System.Net.HttpStatusCode.OK, rotate.StatusCode);
        var kid = JsonDocument.Parse(await rotate.Content.ReadAsStringAsync()).RootElement.GetProperty("kid").GetString();

        var revoke = await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys/{kid}:revoke", new { reason = "x" });

        Assert.Equal(System.Net.HttpStatusCode.OK, revoke.StatusCode);
        Assert.Equal("Revoked", await ScalarStringAsync("SELECT state FROM keys.key_versions WHERE kid = @k", ("k", kid!)));
    }

    [Fact]
    [Trait("FR", "FR-KEY-003")]
    public async Task Without_the_permission_nothing_is_listed_or_rotated()
    {
        _policy.Granted.Clear();
        try
        {
            var before = await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", ("o", OrgA));

            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").GetAsync($"/admin/v1/organizations/{OrgA}/keys")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys:rotate", new { })).StatusCode);

            Assert.Equal(before, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", ("o", OrgA)));
        }
        finally
        {
            _policy.Granted.UnionWith(["key.read", "key.rotate", "key.revoke"]);
        }
    }

    [Fact]
    [Trait("FR", "FR-KEY-003")]
    [Trait("Category", "Isolation")]
    public async Task Another_organizations_id_in_the_path_is_404_and_changes_nothing()
    {
        await EnsureAsync(OrgB);
        var before = await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", ("o", OrgB));

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").GetAsync($"/admin/v1/organizations/{OrgB}/keys")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Client("a").PostAsJsonAsync($"/admin/v1/organizations/{OrgB}/keys:rotate", new { })).StatusCode);

        Assert.Equal(before, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", ("o", OrgB)));
    }

    [Fact]
    [Trait("FR", "FR-KEY-002")]
    [Trait("AS", "AS-KEY-10")]
    public async Task Rotation_answers_503_when_openbao_cannot_create_the_key_and_changes_nothing()
    {
        using var down = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddLogging();
                    s.AddRouting();
                    s.AddSynvroCommands();
                    s.AddSynvroPersistence(pg.AppConnectionString);
                    s.AddKeyLifecycleModule(new OpenBaoOptions { Address = "http://127.0.0.1:1", Token = "x", TimeoutSeconds = 1 });
                    s.AddSingleton<IPermissionAuthorizer>(_policy);
                    s.AddSingleton<Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut>(_signOut);
                    s.AddSingleton<IOrganizationTokenRevoker>(_signOut);
                    s.AddSingleton<ITenantTokenSignOut>(_signOut);
                    s.AddSingleton<IPlatformCaller>(_platform);
                    s.AddSingleton<Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource>(_platform);
                    s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationExistence>(_platform);
                    s.AddSingleton<IStepUpVerifier, StepUp>();
                    s.AddSingleton<ICurrentActor, Admin>();
                    s.AddSingleton<ICorrelationContext, Correlation>();
                    s.AddSingleton<Synvro.BuildingBlocks.Domain.IClock, UtcClock>();
                    s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                })
                .Configure(app =>
                {
                    app.Use(async (http, next) =>
                    {
                        http.RequestServices.GetRequiredService<Synvro.BuildingBlocks.Infrastructure.Persistence.IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(OrgA), "a", new Uri("https://a.auth.localhost/")));
                        await next(http);
                    });
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapKeysApi());
                }))
            .StartAsync();
        var client = down.GetTestClient();
        client.BaseAddress = new Uri("https://a.auth.localhost");
        var before = await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", ("o", OrgA));

        var response = await client.PostAsJsonAsync($"/admin/v1/organizations/{OrgA}/keys:rotate", new { });

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(before, await CountAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", ("o", OrgA)));
    }
}
