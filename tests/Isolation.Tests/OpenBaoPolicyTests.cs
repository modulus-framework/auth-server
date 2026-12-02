using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.KeyLifecycle.Contracts;
using Synvro.Modules.KeyLifecycle.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Gap G-02: each service has its own AppRole and least-privilege policy. A real OpenBao is set up with the shipped <c>deploy/openbao/setup.sh</c>, then the hosts' own clients run under each
/// role: what a service does must work, and everything else must be refused.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class OpenBaoPolicyTests(PostgresFixture pg) : IAsyncLifetime
{
    private const string WebSecret = "test-web-secret-id";
    private const string WorkerSecret = "test-worker-secret-id";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    public async Task InitializeAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Synvro.slnx")))
        {
            root = root.Parent!;
        }

        var directory = Path.Combine(root.FullName, "deploy", "openbao");
        await pg.RunInOpenBaoAsync(directory, ["-e", "BAO_ADDR=http://127.0.0.1:8200", "-e", "BAO_TOKEN=" + PostgresFixture.OpenBaoToken, "-e", "OPENBAO_WEB_SECRET_ID=" + WebSecret, "-e", "OPENBAO_WORKER_SECRET_ID=" + WorkerSecret]);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private OpenBaoOptions Role(string service, string secret) => new() { Address = pg.OpenBaoAddress, RoleId = "synvro-" + service, SecretId = secret, TimeoutSeconds = 5 };

    private HttpClient Client() => new() { BaseAddress = new Uri(pg.OpenBaoAddress + "/"), Timeout = TimeSpan.FromSeconds(5) };

    private sealed record Service(OpenBaoTokenSource Tokens, OpenBaoTransit Transit, OpenBaoKvVault Vault, OpenBaoSecretResolver Secrets);

    private Service As(OpenBaoOptions options, TimeProvider? time = null)
    {
        var tokens = new OpenBaoTokenSource(Client, options, time ?? TimeProvider.System);
        return new Service(tokens, new OpenBaoTransit(Client(), options, tokens), new OpenBaoKvVault(Client(), options, tokens), new OpenBaoSecretResolver(Client(), tokens.GetToken, tokens.Refused));
    }

    private Service Web() => As(Role("web", WebSecret));

    private Service Worker() => As(Role("worker", WorkerSecret));

    private async Task<(HttpStatusCode Status, JsonNode? Body)> CallAsync(string token, HttpMethod method, string path, string? json = null)
    {
        using var client = Client();
        using var request = new HttpRequestMessage(method, "v1/" + path);
        request.Headers.Add("X-Vault-Token", token);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body.Length == 0 ? null : JsonNode.Parse(body));
    }

    private static string KeyName() => $"{Guid.CreateVersion7():N}-{Guid.NewGuid().ToString("N")[..16]}";

    private static Dictionary<string, string> Secret() => new() { ["client_secret"] = "portal-secret-value" };

    private static string PortalPath(Guid organization) => $"organizations/{organization}/account-portal-client";

    private async Task<string> SeedSmtpPasswordAsync(Guid organization)
    {
        var (status, _) = await CallAsync(PostgresFixture.OpenBaoToken, HttpMethod.Post, $"secret/data/synvro/organizations/{organization:D}/smtp", """{"data":{"password":"smtp-password-value"}}""");
        Assert.Equal(HttpStatusCode.OK, status);
        return $"bao://secret/synvro/organizations/{organization:D}/smtp#password";
    }

    private static async Task AssertForbiddenAsync(Func<Task> read) =>
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<HttpRequestException>(read)).StatusCode);

    [Fact]
    [Trait("FR", "FR-KEY-001")]
    public async Task The_web_role_can_do_what_the_web_host_does_and_reads_back_only_its_own_clients_secrets()
    {
        var web = Web();
        var signing = KeyName();
        var wrapping = KeyName();
        var organization = Guid.CreateVersion7();

        Assert.Contains("\"kty\":\"EC\"", await web.Transit.CreateSigningKeyAsync(signing, "kid1", "ES256", default), StringComparison.Ordinal);
        Assert.Equal(64, web.Transit.Sign(signing, "ES256", "input"u8).Length);
        var wrapped = await web.Transit.CreateWrappedDataKeyAsync(wrapping, default);
        Assert.Equal(32, web.Transit.Unwrap(wrapping, wrapped).Length);
        await web.Vault.PutAsync(PortalPath(organization), Secret(), default);
        await web.Vault.PutAsync(PortalPath(organization), Secret(), default); // a retried provisioning step writes again

        // Its portal backend reads the portal client's secret (spec 018 proposal D5); nothing else it can write is readable.
        Assert.Equal("portal-secret-value", await web.Secrets.ResolveAsync($"bao://secret/{PortalPath(organization)}#client_secret", default));
        var smtp = await SeedSmtpPasswordAsync(organization);
        await AssertForbiddenAsync(() => web.Secrets.ResolveAsync(smtp, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => web.Vault.PutAsync($"synvro/organizations/{organization:D}/smtp", Secret(), default));
    }

    [Fact]
    [Trait("FR", "FR-KEY-001")]
    public async Task The_worker_role_can_create_keys_and_read_an_smtp_password_but_cannot_sign_decrypt_or_touch_portal_secrets()
    {
        var worker = Worker();
        var signing = KeyName();
        var wrapping = KeyName();
        var organization = Guid.CreateVersion7();

        await worker.Transit.CreateSigningKeyAsync(signing, "kid1", "ES256", default);
        var wrapped = await worker.Transit.CreateWrappedDataKeyAsync(wrapping, default);
        Assert.Equal("smtp-password-value", await worker.Secrets.ResolveAsync(await SeedSmtpPasswordAsync(organization), default));

        Assert.Throws<KeysUnavailableException>(() => worker.Transit.Sign(signing, "ES256", "input"u8));
        Assert.Throws<KeysUnavailableException>(() => worker.Transit.Unwrap(wrapping, wrapped));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.Vault.PutAsync(PortalPath(organization), Secret(), default));
        await Web().Vault.PutAsync(PortalPath(organization), Secret(), default);
        await AssertForbiddenAsync(() => worker.Secrets.ResolveAsync($"bao://secret/{PortalPath(organization)}#client_secret", default));
    }

    [Fact]
    [Trait("FR", "FR-PLT-002")]
    [Trait("AS", "AS-PLT-21")]
    public async Task Only_the_web_role_stores_and_reads_the_console_clients_secret()
    {
        const string Reference = "bao://secret/platform/console-client#client_secret";
        var web = Web();
        await web.Vault.PutAsync("platform/console-client", Secret(), default);

        Assert.Equal("portal-secret-value", await web.Secrets.ResolveAsync(Reference, default));
        await AssertForbiddenAsync(() => Worker().Secrets.ResolveAsync(Reference, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Worker().Vault.PutAsync("platform/console-client", Secret(), default));
        // Nothing else under the platform path is opened by this.
        await Assert.ThrowsAsync<InvalidOperationException>(() => web.Vault.PutAsync("platform/another", Secret(), default));
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-16")]
    public async Task Only_the_web_role_stores_and_reads_a_tenants_console_secret()
    {
        var organization = Guid.CreateVersion7();
        var path = $"organizations/{organization}/console-client";
        var reference = $"bao://secret/{path}#client_secret";
        var web = Web();
        await web.Vault.PutAsync(path, Secret(), default);
        await web.Vault.PutAsync(path, Secret(), default); // a retried provisioning step writes again

        Assert.Equal("portal-secret-value", await web.Secrets.ResolveAsync(reference, default));
        await AssertForbiddenAsync(() => Worker().Secrets.ResolveAsync(reference, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Worker().Vault.PutAsync(path, Secret(), default));
        // Nothing else of an organization is opened by this.
        await Assert.ThrowsAsync<InvalidOperationException>(() => web.Vault.PutAsync($"organizations/{organization}/another", Secret(), default));
    }

    [Theory]
    [Trait("FR", "FR-KEY-001")]
    [InlineData("web", WebSecret)]
    [InlineData("worker", WorkerSecret)]
    public async Task No_service_role_can_take_keys_out_change_them_or_change_its_own_rights(string service, string secret)
    {
        var token = As(Role(service, secret)).Tokens.GetToken();
        var name = KeyName();
        await Web().Transit.CreateSigningKeyAsync(name, "kid1", "ES256", default);

        (HttpMethod Method, string Path, string? Body)[] calls =
        [
            (HttpMethod.Get, $"transit/export/signing-key/{name}", null),
            (HttpMethod.Get, $"transit/backup/{name}", null),
            (HttpMethod.Post, $"transit/keys/{name}/rotate", "{}"),
            (HttpMethod.Post, $"transit/keys/{name}/config", """{"deletion_allowed":true}"""),
            (HttpMethod.Delete, $"transit/keys/{name}", null),
            (HttpMethod.Get, "transit/keys?list=true", null),
            (HttpMethod.Post, $"transit/encrypt/{name}", """{"plaintext":"aGk="}"""),
            (HttpMethod.Post, "sys/mounts/another", """{"type":"transit"}"""),
            (HttpMethod.Get, $"sys/policies/acl/synvro-{service}", null),
            (HttpMethod.Put, $"sys/policies/acl/synvro-{service}", """{"policy":"path \"*\" { capabilities = [\"read\"] }"}"""),
            (HttpMethod.Get, $"auth/approle/role/synvro-{service}", null),
            (HttpMethod.Post, "auth/approle/role/synvro-web/secret-id", "{}"),
            (HttpMethod.Get, "secret/metadata/organizations?list=true", null),
            (HttpMethod.Post, "auth/token/create", "{}"),
        ];
        foreach (var (method, path, body) in calls)
        {
            var (status, _) = await CallAsync(token, method, path, body);
            Assert.True(status == HttpStatusCode.Forbidden, $"{method} {path} must be forbidden for {service}, got {(int)status}");
        }

        var (_, looked) = await CallAsync(PostgresFixture.OpenBaoToken, HttpMethod.Post, "auth/token/lookup", new JsonObject { ["token"] = token }.ToJsonString());
        Assert.Equal(["synvro-" + service], looked!["data"]!["policies"]!.AsArray().Select(p => p!.GetValue<string>()));
    }

    [Fact]
    [Trait("FR", "FR-KEY-001")]
    public async Task The_portal_policy_reads_portal_secrets_and_nothing_else()
    {
        var (_, issued) = await CallAsync(PostgresFixture.OpenBaoToken, HttpMethod.Post, "auth/approle/role/synvro-portal-bff/secret-id", "{}");
        var (_, id) = await CallAsync(PostgresFixture.OpenBaoToken, HttpMethod.Get, "auth/approle/role/synvro-portal-bff/role-id");
        var portal = As(new OpenBaoOptions { Address = pg.OpenBaoAddress, RoleId = id!["data"]!["role_id"]!.GetValue<string>(), SecretId = issued!["data"]!["secret_id"]!.GetValue<string>() });
        var organization = Guid.CreateVersion7();
        await Web().Vault.PutAsync(PortalPath(organization), Secret(), default);

        Assert.Equal("portal-secret-value", await portal.Secrets.ResolveAsync($"bao://secret/{PortalPath(organization)}#client_secret", default));
        var smtp = await SeedSmtpPasswordAsync(organization);
        await AssertForbiddenAsync(() => portal.Secrets.ResolveAsync(smtp, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => portal.Vault.PutAsync(PortalPath(organization), Secret(), default));
        await Assert.ThrowsAsync<KeysUnavailableException>(() => portal.Transit.CreateSigningKeyAsync(KeyName(), "kid1", "ES256", default));
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    public async Task A_wrong_secret_id_or_token_gets_nothing_and_no_message_shows_it()
    {
        var wrongRole = As(Role("web", "wrong-secret-id-value"));
        var failure = Assert.Throws<KeysUnavailableException>(() => wrongRole.Tokens.GetToken());
        Assert.DoesNotContain("wrong-secret-id-value", failure.ToString(), StringComparison.Ordinal);
        var write = await Assert.ThrowsAsync<InvalidOperationException>(() => wrongRole.Vault.PutAsync(PortalPath(Guid.CreateVersion7()), Secret(), default));
        Assert.DoesNotContain("wrong-secret-id-value", write.ToString(), StringComparison.Ordinal);

        var wrongToken = As(new OpenBaoOptions { Address = pg.OpenBaoAddress, Token = "wrong-token-value" });
        var refused = await Assert.ThrowsAsync<KeysUnavailableException>(() => wrongToken.Transit.CreateSigningKeyAsync(KeyName(), "kid1", "ES256", default));
        Assert.DoesNotContain("wrong-token-value", refused.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-KEY-001")]
    public async Task A_service_signs_in_again_before_its_token_expires_and_after_it_was_revoked()
    {
        var clock = new Clock();
        var worker = As(Role("worker", WorkerSecret), clock);
        var first = worker.Tokens.GetToken();
        clock.Now = clock.Now.AddMinutes(39);
        Assert.Equal(first, worker.Tokens.GetToken());
        clock.Now = clock.Now.AddMinutes(2); // past two thirds of the one hour lease
        var second = worker.Tokens.GetToken();
        Assert.NotEqual(first, second);

        // Revoked: the call that finds out fails, the next one signs in again.
        var reference = await SeedSmtpPasswordAsync(Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.NoContent, (await CallAsync(PostgresFixture.OpenBaoToken, HttpMethod.Post, "auth/token/revoke", new JsonObject { ["token"] = second }.ToJsonString())).Status);
        await AssertForbiddenAsync(() => worker.Secrets.ResolveAsync(reference, default));
        Assert.Equal("smtp-password-value", await worker.Secrets.ResolveAsync(reference, default));
    }

    [Fact]
    [Trait("FR", "FR-KEY-001")]
    public void A_sign_in_that_fails_keeps_the_working_token_until_it_expires_and_no_longer()
    {
        var clock = new Clock();
        var options = Role("worker", WorkerSecret);
        var worker = As(options, clock);
        var token = worker.Tokens.GetToken();

        options.SecretId = "no-longer-valid";
        clock.Now = clock.Now.AddMinutes(41);
        Assert.Equal(token, worker.Tokens.GetToken());
        clock.Now = clock.Now.AddMinutes(20);
        Assert.Throws<KeysUnavailableException>(() => worker.Tokens.GetToken());
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [InlineData("token", "role", "secret")]
    [InlineData("token", "", "secret")]
    [InlineData("", "role", "")]
    [InlineData("", "", "secret")]
    [InlineData("", "", "")]
    public void Incomplete_or_ambiguous_credentials_stop_the_host(string token, string role, string secret)
    {
        var options = new OpenBaoOptions { Address = "http://openbao:8200", Token = token, RoleId = role, SecretId = secret };

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddKeyLifecycleModule(options));

        Assert.Contains("OpenBao:", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-NTF-001")]
    [Trait("AS", "AS-NTF-01")]
    public async Task The_registration_the_hosts_use_resolves_an_organization_smtp_password()
    {
        var services = new ServiceCollection();
        services.AddKeyLifecycleModule(Role("worker", WorkerSecret));
        await using var provider = services.BuildServiceProvider();

        var resolver = provider.GetRequiredService<ISecretResolver>();

        Assert.Equal("smtp-password-value", await resolver.ResolveAsync(await SeedSmtpPasswordAsync(Guid.CreateVersion7()), default));
    }
}
