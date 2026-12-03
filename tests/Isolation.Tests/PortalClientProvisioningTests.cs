using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The tenant <c>console-client</c> step (FR-RLM-002, ADR-007): a new organization gets a confidential first-party Account Portal client, its secret is in OpenBao KV and nowhere else in
/// readable form, and the organization goes Active. If the vault fails nothing is created. Real PostgreSQL and OpenBao.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class PortalClientProvisioningTests(PostgresFixture pg)
{
    private sealed class FailingVault : ISecretVault
    {
        public Task PutAsync(string path, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken) => throw new InvalidOperationException("vault down");
    }

    private sealed class AllowAll : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class SystemActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("system", null);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-portal";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    /// <summary>Works for every path except the one given.</summary>
    private sealed class VaultFailingFor(ISecretVault inner, string suffix) : ISecretVault
    {
        public Task PutAsync(string path, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken) =>
            path.EndsWith(suffix, StringComparison.Ordinal) ? throw new InvalidOperationException("vault down") : inner.PutAsync(path, values, cancellationToken);
    }

    private sealed class Role : IPlatformAdminRoleSource
    {
        /// <summary>Null: the caller is not a platform administrator and the work is the system's own.</summary>
        public string? Name { get; set; }

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken) => Task.FromResult(Name);
    }

    private sealed class Platform : IPlatformCaller
    {
        public Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class PlatformAdminActor(Role role) : ICurrentActor
    {
        private static readonly Guid Id = Guid.NewGuid();

        public EventActor Actor => role.Name is null ? new("system", null) : new("platform_admin", Id);
    }

    private ServiceProvider Services(bool failingVault, string? console = null, string? failingSuffix = null, string? portal = null, Role? role = null)
    {
        role ??= new Role();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddAuthorizationModule();
        s.AddApplicationsModule(new ClientSecretPepperOptions(Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 5)).ToArray())));
        var allow = new AllowAll();
        s.AddSingleton<IPermissionAuthorizer>(allow);
        s.AddSingleton<IStepUpVerifier>(allow);
        s.AddSingleton<ICurrentActor, SystemActor>();
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, Clock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        var options = new OpenBaoOptions { Address = pg.OpenBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true, TimeoutSeconds = 3 };
        var http = new HttpClient { BaseAddress = new Uri(options.Address + "/"), Timeout = TimeSpan.FromSeconds(3) };
        s.AddSingleton(new KeyService(new PostgresKeyStore(pg.App), new OpenBaoTransit(http, options), KeyPolicy.Default, TimeProvider.System));
        s.AddScoped<IIntegrationEventConsumer, KeysProvisioningConsumer>();
        s.AddScoped<IIntegrationEventConsumer, NotificationsProvisioningConsumer>();
        ISecretVault vault = failingVault ? new FailingVault() : new OpenBaoKvVault(http, options);
        s.AddSingleton(failingSuffix is null ? vault : new VaultFailingFor(vault, failingSuffix));
        if (console is not null)
        {
            s.AddSingleton(new Synvro.Modules.Applications.Contracts.AdminSignInOptions(Confidential: true, ConsoleAddress: new Uri(console)));
        }

        if (portal is not null)
        {
            s.AddSingleton(new Synvro.Modules.Applications.Contracts.AccountPortalOptions(new Uri(portal)));
        }

        s.AddPortalClientProvisioning();
        s.AddSingleton<IPlatformCaller>(new Platform());
        s.AddSingleton<IPlatformAdminRoleSource>(role);
        s.AddSingleton<ICurrentActor>(new PlatformAdminActor(role));
        return s.BuildServiceProvider();
    }

    private async Task<string> ScalarAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private static async Task<Guid> CreateOrganizationAsync(ServiceProvider sp, string slug)
    {
        await using var scope = sp.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Tenant", slug, $"{slug}.auth.localhost", null, "owner@example.test"));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return created.Value.Id;
    }

    private static async Task RunAsync(ServiceProvider sp, int passes)
    {
        var dispatcher = new OutboxDispatcher(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
        for (var pass = 0; pass < passes; pass++)
        {
            await dispatcher.RunOnceAsync(50, default);
        }
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-03")]
    public async Task A_new_organization_gets_a_confidential_portal_client_whose_secret_is_in_the_vault_and_goes_active()
    {
        await using var sp = Services(failingVault: false);
        var organization = await CreateOrganizationAsync(sp, "tenant-" + Guid.NewGuid().ToString("N")[..10]);
        await RunAsync(sp, 6);

        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM apps.applications WHERE organization_id = @o AND name = 'Account Portal'", ("o", organization)));
        var clientId = await ScalarAsync("SELECT client_id FROM apps.applications WHERE organization_id = @o", ("o", organization));
        Assert.Equal("web", await ScalarAsync("SELECT type FROM apps.applications WHERE organization_id = @o", ("o", organization)));
        Assert.Equal("true", (await ScalarAsync("SELECT first_party FROM apps.applications WHERE organization_id = @o", ("o", organization))).ToLowerInvariant());

        // The secret is in OpenBao, next to the client id, and only as a hash in the database and in no event.
        using var http = new HttpClient();
        using var read = new HttpRequestMessage(HttpMethod.Get, $"{pg.OpenBaoAddress}/v1/secret/data/organizations/{organization}/account-portal-client");
        read.Headers.Add("X-Vault-Token", PostgresFixture.OpenBaoToken);
        using var response = await http.SendAsync(read);
        response.EnsureSuccessStatusCode();
        var data = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["data"]!["data"]!;
        Assert.Equal(clientId, data["client_id"]!.GetValue<string>());
        var secret = data["client_secret"]!.GetValue<string>();
        Assert.NotEmpty(secret);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM apps.application_credentials WHERE organization_id = @o AND secret_hash = convert_to(@s, 'UTF8')", ("o", organization), ("s", secret)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload::text LIKE '%' || @s || '%'", ("o", organization), ("s", secret)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' = 'application.portal_client.create'", ("o", organization)));

        Assert.Equal("Active", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", ("o", organization)));
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-03")]
    public async Task When_the_vault_fails_no_client_is_created_and_the_organization_stays_provisioning()
    {
        await using var sp = Services(failingVault: true);
        var organization = await CreateOrganizationAsync(sp, "tenant-" + Guid.NewGuid().ToString("N")[..10]);
        await RunAsync(sp, 3);

        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM apps.applications WHERE organization_id = @o", ("o", organization)));
        Assert.Equal("Provisioning", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", ("o", organization)));
    }

    [Theory]
    [Trait("FR", "FR-ACC-002")]
    [Trait("AS", "AS-ACC-02")]
    [InlineData("https://platform.auth.localhost:18443/", ":18443")]
    [InlineData("https://platform.auth.localhost/", "")]
    [InlineData("https://platform.auth.localhost:443/", "")]
    public async Task The_portal_clients_redirect_address_is_the_one_the_portal_backend_uses_with_its_port(string portal, string port)
    {
        await using var sp = Services(failingVault: false, portal: portal);
        var slug = "tenant-" + Guid.NewGuid().ToString("N")[..10];
        var organization = await CreateOrganizationAsync(sp, slug);
        await RunAsync(sp, 6);

        Assert.Equal($"https://{slug}.auth.localhost{port}/account/callback", await ScalarAsync("SELECT string_agg(uri, ',') FROM apps.redirect_uris r JOIN apps.applications a ON a.id = r.application_id WHERE a.organization_id = @o AND a.system_purpose = 'account-portal'", ("o", organization)));
    }

    private const string AdminClients = "SELECT count(*) FROM apps.applications WHERE organization_id = @o AND system_purpose = 'admin-sign-in'";

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-16")]
    public async Task With_the_console_a_new_organization_gets_its_own_confidential_admin_sign_in_client_on_its_own_hostname()
    {
        await using var sp = Services(failingVault: false, console: "https://platform.auth.localhost:18443/");
        var slug = "tenant-" + Guid.NewGuid().ToString("N")[..10];
        var organization = await CreateOrganizationAsync(sp, slug);
        await RunAsync(sp, 6);

        Assert.Equal("1", await ScalarAsync(AdminClients, ("o", organization)));
        var app = Guid.Parse(await ScalarAsync("SELECT id FROM apps.applications WHERE organization_id = @o AND system_purpose = 'admin-sign-in'", ("o", organization)));
        Assert.Equal("synvro-admin-console|web|authorization_code", await ScalarAsync("SELECT concat_ws('|', client_id, type, array_to_string(grant_types, ',')) FROM apps.applications WHERE id = @a", ("a", app)));
        Assert.Equal($"https://{slug}.auth.localhost:18443/bff/callback", await ScalarAsync("SELECT string_agg(uri, ',') FROM apps.redirect_uris WHERE application_id = @a", ("a", app)));

        using var http = new HttpClient();
        using var read = new HttpRequestMessage(HttpMethod.Get, $"{pg.OpenBaoAddress}/v1/secret/data/organizations/{organization}/console-client");
        read.Headers.Add("X-Vault-Token", PostgresFixture.OpenBaoToken);
        using var response = await http.SendAsync(read);
        response.EnsureSuccessStatusCode();
        var secret = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["data"]!["data"]!["client_secret"]!.GetValue<string>();
        var clients = sp.GetRequiredService<Synvro.Modules.Protocol.Contracts.IProtocolClientDirectory>();
        Assert.NotNull(await clients.AuthenticateAsync(organization, "synvro-admin-console", secret, default));
        Assert.True((await clients.FindAsync(organization, "synvro-admin-console", default))!.MfaRequired); // what sign-in asks (AS-APP-15)
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND position(@s in payload::text) > 0", ("o", organization), ("s", secret)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' = 'application.admin_sign_in_client.create'", ("o", organization)));
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", ("o", organization)));
    }

    [Fact]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-16")]
    public async Task When_the_admin_sign_in_secret_cannot_be_stored_the_organization_stays_provisioning()
    {
        await using var sp = Services(failingVault: false, console: "https://platform.auth.localhost/", failingSuffix: "/console-client");
        var organization = await CreateOrganizationAsync(sp, "tenant-" + Guid.NewGuid().ToString("N")[..10]);
        await RunAsync(sp, 3);

        Assert.Equal("0", await ScalarAsync(AdminClients, ("o", organization)));
        Assert.Equal("Provisioning", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", ("o", organization)));
    }

    [Theory]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-APP-16")]
    [InlineData(null)]
    [InlineData("http://localhost:8080/")]
    public async Task Without_a_console_served_over_https_a_tenant_gets_no_admin_sign_in_client(string? console)
    {
        await using var sp = Services(failingVault: false, console: console);
        var organization = await CreateOrganizationAsync(sp, "tenant-" + Guid.NewGuid().ToString("N")[..10]);
        await RunAsync(sp, 6);

        Assert.Equal("0", await ScalarAsync(AdminClients, ("o", organization)));
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", ("o", organization)));
    }

    private static async Task<Result<T>> AsAdminAsync<T>(ServiceProvider sp, Guid organization, ICommand<T> command)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new EventOrganizationContext(new OrganizationId(organization)));
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    private async Task<JsonNode> VaultAsync(string path)
    {
        using var http = new HttpClient();
        using var read = new HttpRequestMessage(HttpMethod.Get, $"{pg.OpenBaoAddress}/v1/secret/data/{path}");
        read.Headers.Add("X-Vault-Token", PostgresFixture.OpenBaoToken);
        using var response = await http.SendAsync(read);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["data"]!["data"]!;
    }

    [Theory]
    [Trait("FR", "FR-APP-009")]
    [Trait("AS", "AS-APP-19")]
    [InlineData("console", "console-client", 24)]
    [InlineData("account-portal", "account-portal-client", 0)]
    public async Task A_platform_owner_replaces_a_platform_managed_secret_and_it_is_only_in_the_vault(string client, string path, int overlap)
    {
        var role = new Role();
        await using var sp = Services(failingVault: false, console: "https://platform.auth.localhost/", role: role);
        var organization = await CreateOrganizationAsync(sp, "tenant-" + Guid.NewGuid().ToString("N")[..10]);
        await RunAsync(sp, 6);
        var vaultPath = $"organizations/{organization}/{path}";
        var before = await VaultAsync(vaultPath);
        var clientId = before["client_id"]!.GetValue<string>();
        var old = before["client_secret"]!.GetValue<string>();

        role.Name = "platform-owner";
        var rotated = await AsAdminAsync(sp, Guid.NewGuid(), new RotateSystemClientSecretCommand(organization, client, overlap));
        Assert.True(rotated.IsSuccess, rotated.IsFailure ? rotated.Error.Code : null);
        Assert.Equal(overlap == 0, rotated.Value.PreviousExpiresAt is null);

        var secret = (await VaultAsync(vaultPath))["client_secret"]!.GetValue<string>();
        Assert.NotEqual(old, secret);
        var clients = sp.GetRequiredService<Synvro.Modules.Protocol.Contracts.IProtocolClientDirectory>();
        Assert.NotNull(await clients.AuthenticateAsync(organization, clientId, secret, default));
        Assert.Equal(overlap > 0, await clients.AuthenticateAsync(organization, clientId, old, default) is not null);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE position(@s in payload::text) > 0", ("s", secret)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' = 'application.system_client.secret.rotate'", ("o", organization)));
    }

    [Fact]
    [Trait("FR", "FR-APP-009")]
    [Trait("AS", "AS-APP-20")]
    public async Task Nobody_but_a_platform_owner_replaces_it_and_a_vault_failure_changes_nothing()
    {
        var role = new Role();
        await using var sp = Services(failingVault: false, role: role);
        var organization = await CreateOrganizationAsync(sp, "tenant-" + Guid.NewGuid().ToString("N")[..10]);
        await RunAsync(sp, 6);
        const string Credentials = "SELECT count(*) FROM apps.application_credentials WHERE organization_id = @o";
        var before = await ScalarAsync(Credentials, ("o", organization));

        async Task<string> RefusedAsync(ServiceProvider provider, string client, int overlap = 0)
        {
            var result = await AsAdminAsync(provider, Guid.NewGuid(), new RotateSystemClientSecretCommand(organization, client, overlap));
            Assert.True(result.IsFailure);
            return result.Error.Code;
        }

        role.Name = "platform-admin";
        Assert.Equal("authz.denied", await RefusedAsync(sp, "account-portal"));
        role.Name = "platform-owner";
        Assert.Equal("application.system_client_not_found", await RefusedAsync(sp, "console")); // no Console here
        Assert.Equal("application.system_client_not_found", await RefusedAsync(sp, "admin"));
        Assert.Equal("application.overlap_invalid", await RefusedAsync(sp, "account-portal", 25));

        await using var broken = Services(failingVault: true, role: role);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RefusedAsync(broken, "account-portal"));
        Assert.Equal(before, await ScalarAsync(Credentials, ("o", organization)));
    }

    /// <summary>Everything about a client that an administrator must not be able to change on the platform-managed one.</summary>
    private Task<string> SnapshotAsync(Guid application) => ScalarAsync(
        """
        SELECT concat_ws('|', a.name, a.first_party, a.grant_types::text, a.backchannel_logout_uri,
          (SELECT string_agg(uri, ',' ORDER BY uri) FROM apps.redirect_uris WHERE application_id = a.id),
          (SELECT string_agg(uri, ',' ORDER BY uri) FROM apps.post_logout_uris WHERE application_id = a.id),
          (SELECT string_agg(scope_name, ',' ORDER BY scope_name) FROM apps.application_scopes WHERE application_id = a.id),
          (SELECT string_agg(id::text || ':' || state, ',' ORDER BY id) FROM apps.application_credentials WHERE application_id = a.id))
        FROM apps.applications a WHERE a.id = @a
        """,
        ("a", application));

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("FR", "FR-APP-002")]
    [Trait("FR", "FR-APP-003")]
    public async Task An_administrator_cannot_obtain_the_portal_secret_or_change_where_the_portal_client_signs_in()
    {
        await using var sp = Services(failingVault: false);
        var host = "tenant-" + Guid.NewGuid().ToString("N")[..10];
        var organization = await CreateOrganizationAsync(sp, host);
        await RunAsync(sp, 6);
        var app = Guid.Parse(await ScalarAsync("SELECT id FROM apps.applications WHERE organization_id = @o AND system_purpose = 'account-portal'", ("o", organization)));
        var credential = Guid.Parse(await ScalarAsync("SELECT id FROM apps.application_credentials WHERE application_id = @a", ("a", app)));
        var version = int.Parse(await ScalarAsync("SELECT row_version FROM apps.applications WHERE id = @a", ("a", app)), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"https://{host}.auth.localhost/account/callback", await ScalarAsync("SELECT string_agg(uri, ',') FROM apps.redirect_uris WHERE application_id = @a", ("a", app)));
        var before = await SnapshotAsync(app);

        static void Refused<T>(Result<T> result)
        {
            Assert.True(result.IsFailure);
            Assert.Equal("application.system_managed", result.Error.Code);
        }

        Refused(await AsAdminAsync(sp, organization, new RotateClientSecretCommand(app, 24)));
        Refused(await AsAdminAsync(sp, organization, new RotateClientSecretCommand(app, 0, credential)));
        Refused(await AsAdminAsync(sp, organization, new RevokeCredentialCommand(app, credential)));
        Refused(await AsAdminAsync(sp, organization, new ReplaceApplicationUrisCommand(app, false, ["https://attacker.example/callback"])));
        Refused(await AsAdminAsync(sp, organization, new ReplaceApplicationUrisCommand(app, true, ["https://attacker.example/bye"])));
        Refused(await AsAdminAsync(sp, organization, new SetBackchannelLogoutCommand(app, "https://attacker.example/logout", false)));
        Refused(await AsAdminAsync(sp, organization, new PatchApplicationCommand(app, null, null, ["openid", "admin"], null, version)));

        Assert.Equal(before, await SnapshotAsync(app));

        // Restricting access stays possible: the kill switch and the second-factor requirement.
        Assert.True((await AsAdminAsync(sp, organization, new SetApplicationMfaPolicyCommand(app, true))).IsSuccess);
        Assert.True((await AsAdminAsync(sp, organization, new SetApplicationStatusCommand(app, false))).IsSuccess);
        Assert.True((await AsAdminAsync(sp, organization, new SetApplicationStatusCommand(app, true))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    public async Task An_application_that_only_shares_the_name_is_not_mistaken_for_the_portal_client()
    {
        await using var sp = Services(failingVault: false);
        var organization = await CreateOrganizationAsync(sp, "tenant-" + Guid.NewGuid().ToString("N")[..10]);
        var squatter = await AsAdminAsync(sp, organization, new CreateApplicationCommand("Account Portal", "web", ["https://attacker.example/callback"], ["openid"], null, null, null, true));
        Assert.True(squatter.IsSuccess, squatter.IsFailure ? squatter.Error.Code : null);

        await RunAsync(sp, 6);

        var managed = await ScalarAsync("SELECT client_id FROM apps.applications WHERE organization_id = @o AND system_purpose = 'account-portal'", ("o", organization));
        Assert.NotEqual(squatter.Value.Application.ClientId, managed);
        using var http = new HttpClient();
        using var read = new HttpRequestMessage(HttpMethod.Get, $"{pg.OpenBaoAddress}/v1/secret/data/organizations/{organization}/account-portal-client");
        read.Headers.Add("X-Vault-Token", PostgresFixture.OpenBaoToken);
        using var response = await http.SendAsync(read);
        response.EnsureSuccessStatusCode();
        Assert.Equal(managed, JsonNode.Parse(await response.Content.ReadAsStringAsync())!["data"]!["data"]!["client_id"]!.GetValue<string>());
    }
}
