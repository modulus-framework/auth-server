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
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The bootstrap admin client (FR-PLT-002, AS-PLT-04 in its bootstrap form): once setup completes, the Platform Organization gets an <c>m2m</c> client with scope <c>admin</c> holding the
/// <c>organization-owner</c> role, its secret is shown once and stored only as a hash, and reporting the <c>console-client</c> step lets the organization become Active. Real PostgreSQL and OpenBao.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class BootstrapAdminClientTests(PostgresFixture pg)
{
    private sealed class Sink : IBootstrapSecretSink
    {
        public List<(string ClientId, string Secret)> Shown { get; } = [];

        public Task ShowOnceAsync(string clientId, string clientSecret, CancellationToken cancellationToken)
        {
            Shown.Add((clientId, clientSecret));
            return Task.CompletedTask;
        }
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
        public string Id => "it-bootstrap";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private ServiceProvider Services(Sink sink)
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
        s.AddSingleton<IBootstrapSecretSink>(sink);
        s.AddScoped<IIntegrationEventConsumer, PlatformConsoleClientConsumer>();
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
    [Trait("AS", "AS-PLT-04")]
    public async Task Setup_completion_creates_one_admin_client_with_the_owner_role_shows_its_secret_once_and_lets_the_organization_go_active()
    {
        var sink = new Sink();
        await using var sp = Services(sink);
        var slug = "boot-" + Guid.NewGuid().ToString("N")[..10];
        Guid organization;
        await using (var scope = sp.CreateAsyncScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Platform stand-in", slug, $"{slug}.auth.localhost", null, "owner@example.test"));
            Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
            organization = created.Value.Id;
            await scope.ServiceProvider.GetRequiredService<IOrganizationEventPublisher>().PublishAsync(
                EventEnvelope.Create(PlatformEventTypes.SetupCompleted, new OrganizationId(organization), "it", new EventActor("system", null), new PlatformSetupCompleted(organization, Guid.CreateVersion7()), new Clock()),
                default);
        }

        var dispatcher = new OutboxDispatcher(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
        for (var pass = 0; pass < 6; pass++)
        {
            await dispatcher.RunOnceAsync(50, default);
        }

        // One client, admin scope only, machine to machine, first party, with a hashed credential.
        // The dispatcher is shared by every organization in this database, so look only at this one's client.
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM apps.applications WHERE organization_id = @o", ("o", organization)));
        var clientId = await ScalarAsync("SELECT client_id FROM apps.applications WHERE organization_id = @o", ("o", organization));
        var shown = Assert.Single(sink.Shown, x => x.ClientId == clientId);
        Assert.Equal("admin", await ScalarAsync("SELECT string_agg(scope_name, ',') FROM apps.application_scopes WHERE organization_id = @o", ("o", organization)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM apps.application_credentials WHERE organization_id = @o AND secret_hash = convert_to(@s, 'UTF8')", ("o", organization), ("s", shown.Secret))); // stored hashed, not as shown
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND subject_type = 'client' AND role_ref = 'organization-owner'", ("o", organization)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload->>'action' = 'application.bootstrap_client.create'", ("o", organization)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload::text LIKE '%' || @s || '%'", ("o", organization), ("s", shown.Secret))); // the secret is in no event

        // Every provisioning step is now reported, so the organization is served.
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", ("o", organization)));

        // A repeat of the same event creates nothing and shows nothing.
        await using (var scope = sp.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IOrganizationEventPublisher>().PublishAsync(
                EventEnvelope.Create(PlatformEventTypes.SetupCompleted, new OrganizationId(organization), "it2", new EventActor("system", null), new PlatformSetupCompleted(organization, Guid.CreateVersion7()), new Clock()),
                default);
        }

        for (var pass = 0; pass < 3; pass++)
        {
            await dispatcher.RunOnceAsync(50, default);
        }

        Assert.Single(sink.Shown, x => x.ClientId == clientId);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM apps.applications WHERE organization_id = @o", ("o", organization)));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND subject_type = 'client'", ("o", organization)));
    }
}
