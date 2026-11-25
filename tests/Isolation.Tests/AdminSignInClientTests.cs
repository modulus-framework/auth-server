using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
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
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The admin sign-in client (FR-PLT-002, FR-APP-008, AS-PLT-04): once setup completes, the Platform Organization gets one public client with the configured redirect address, no credential and
/// no role, and reporting the <c>console-client</c> step lets the organization become Active. No machine credential exists. Real PostgreSQL and OpenBao.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class AdminSignInClientTests(PostgresFixture pg)
{
    private const string Callback = "http://127.0.0.1:8765/callback";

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
        public string Id => "it-bootstrap";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed class Vault : Synvro.BuildingBlocks.Application.Secrets.ISecretVault
    {
        public List<(string Path, IReadOnlyDictionary<string, string> Values)> Puts { get; } = [];

        public bool Fails { get; set; }

        public Task PutAsync(string path, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken)
        {
            if (Fails)
            {
                throw new InvalidOperationException("vault down");
            }

            Puts.Add((path, values));
            return Task.CompletedTask;
        }
    }

    [Fact]
    [Trait("FR", "FR-PLT-002")]
    [Trait("AS", "AS-PLT-21")]
    public async Task With_the_console_the_sign_in_client_is_confidential_and_its_secret_goes_to_the_vault_first()
    {
        var vault = new Vault { Fails = true };
        await using var sp = Services(s =>
        {
            s.AddSingleton<Synvro.BuildingBlocks.Application.Secrets.ISecretVault>(vault);
            s.AddSingleton(new Synvro.Modules.Applications.Contracts.AdminSignInOptions(Confidential: true));
        });
        var port = sp.GetRequiredService<Synvro.Modules.Applications.Contracts.IAdminSignInClientPort>();
        var organization = Guid.CreateVersion7();
        var Count = "SELECT count(*) FROM apps.applications WHERE organization_id = @o";

        await Assert.ThrowsAsync<InvalidOperationException>(() => port.EnsureAsync(organization, [Callback], default));
        Assert.Equal("0", await ScalarAsync(Count, ("o", organization)));

        vault.Fails = false;
        var created = await port.EnsureAsync(organization, [Callback], default);
        await port.EnsureAsync(organization, [Callback], default); // a repeat must not replace the secret

        var put = Assert.Single(vault.Puts);
        Assert.Equal("platform/console-client", put.Path);
        Assert.Equal("synvro-admin-console", put.Values["client_id"]);
        var secret = put.Values["client_secret"];
        Assert.True(secret.Length >= 32);
        Assert.Equal("1", await ScalarAsync(Count, ("o", organization)));
        Assert.Equal("web authorization_code", await ScalarAsync("SELECT type || ' ' || array_to_string(grant_types, ',') FROM apps.applications WHERE id = @id", ("id", created.ApplicationId)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM apps.application_credentials WHERE application_id = @id", ("id", created.ApplicationId)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND position(@s in payload::text) > 0", ("o", organization), ("s", secret)));
        var clients = sp.GetRequiredService<Synvro.Modules.Protocol.Contracts.IProtocolClientDirectory>();
        Assert.NotNull(await clients.AuthenticateAsync(organization, "synvro-admin-console", secret, default));
        Assert.Null(await clients.AuthenticateAsync(organization, "synvro-admin-console", "wrong", default));
    }

    private ServiceProvider Services(Action<IServiceCollection>? also = null)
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
        s.AddSingleton(new KeyService(new PostgresKeyStore(pg.App), new OpenBaoTransit(new HttpClient { BaseAddress = new Uri(options.Address + "/"), Timeout = TimeSpan.FromSeconds(3) }, options), KeyPolicy.Default, TimeProvider.System));
        s.AddScoped<IIntegrationEventConsumer, KeysProvisioningConsumer>();
        s.AddScoped<IIntegrationEventConsumer, NotificationsProvisioningConsumer>();
        s.AddSingleton(new PlatformOptions("platform.auth.localhost", AdminSignInRedirectUris: [Callback]));
        s.AddScoped<IIntegrationEventConsumer, PlatformConsoleClientConsumer>();
        also?.Invoke(s);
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

    [Fact]
    [Trait("FR", "FR-PLT-002")]
    [Trait("FR", "FR-APP-008")]
    [Trait("AS", "AS-PLT-04")]
    public async Task Setup_completion_creates_only_the_admin_sign_in_client_without_credential_or_role_and_lets_the_organization_go_active()
    {
        await using var sp = Services();
        var slug = "boot-" + Guid.NewGuid().ToString("N")[..10];
        Guid organization;
        await using (var scope = sp.CreateAsyncScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Platform stand-in", slug, $"{slug}.auth.localhost", null, "owner@example.test"));
            Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
            organization = created.Value.Id;
        }

        var dispatcher = new OutboxDispatcher(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
        async Task CompleteSetupEventAsync(string correlation)
        {
            await using (var scope = sp.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IOrganizationEventPublisher>().PublishAsync(
                    EventEnvelope.Create(PlatformEventTypes.SetupCompleted, new OrganizationId(organization), correlation, new EventActor("system", null), new PlatformSetupCompleted(organization, Guid.CreateVersion7()), new Clock()),
                    default);
            }

            for (var pass = 0; pass < 6; pass++)
            {
                await dispatcher.RunOnceAsync(50, default);
            }
        }

        await CompleteSetupEventAsync("it");

        // The dispatcher is shared by every organization in this database, so look only at this one.
        async Task AssertOneSignInClientAsync()
        {
            Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM apps.applications WHERE organization_id = @o", ("o", organization)));
            Assert.Equal("synvro-admin-console|spa|admin-sign-in|true", await ScalarAsync("SELECT concat_ws('|', client_id, type, system_purpose, first_party::text) FROM apps.applications WHERE organization_id = @o", ("o", organization)));
            Assert.Equal(Callback, await ScalarAsync("SELECT string_agg(uri, ',') FROM apps.redirect_uris WHERE organization_id = @o", ("o", organization)));
            Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM apps.application_credentials WHERE organization_id = @o", ("o", organization)));
            Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND subject_type = 'client'", ("o", organization)));
        }

        await AssertOneSignInClientAsync();
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' = 'application.admin_sign_in_client.create'", ("o", organization)));
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", ("o", organization)));

        // A repeat of the same event changes nothing.
        await CompleteSetupEventAsync("it2");
        await AssertOneSignInClientAsync();
    }
}
