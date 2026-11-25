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
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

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

    private ServiceProvider Services(bool failingVault)
    {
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
        s.AddSingleton<ISecretVault>(failingVault ? new FailingVault() : new OpenBaoKvVault(http, options));
        s.AddPortalClientProvisioning();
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
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Tenant", slug, $"{slug}.auth.localhost", null));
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
}
