using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Organization provisioning through the outbox (FR-RLM-002, AS-RLM-03): creating an organization publishes <c>organization.created</c>; the key, authorization and notification modules each react
/// and report their step; the saga activates the organization only when every step is done. Real PostgreSQL and OpenBao, the real dispatcher and the real consumers.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class ProvisioningViaOutboxTests(PostgresFixture pg)
{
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
        public string Id => "it-provisioning";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private ServiceProvider Services(bool withKeys = true, string? openBao = null)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        var allow = new AllowAll();
        s.AddSingleton<IPermissionAuthorizer>(allow);
        s.AddSingleton<IStepUpVerifier>(allow);
        s.AddSingleton<ICurrentActor, SystemActor>();
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, Clock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        if (withKeys)
        {
            var options = new OpenBaoOptions { Address = openBao ?? pg.OpenBaoAddress, Token = PostgresFixture.OpenBaoToken, EnsureMount = true, TimeoutSeconds = 3 };
            s.AddSingleton(new KeyService(new PostgresKeyStore(pg.App), new OpenBaoTransit(new HttpClient { BaseAddress = new Uri(options.Address + "/"), Timeout = TimeSpan.FromSeconds(3) }, options), KeyPolicy.Default, TimeProvider.System));
            s.AddScoped<IIntegrationEventConsumer, KeysProvisioningConsumer>();
        }

        s.AddScoped<IIntegrationEventConsumer, RbacDefaultsProvisioningConsumer>();
        s.AddScoped<IIntegrationEventConsumer, NotificationsProvisioningConsumer>();
        return s.BuildServiceProvider();
    }

    private static OutboxDispatcher Dispatcher(ServiceProvider sp) => new(sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);

    private async Task<Dictionary<string, string>> StepsAsync(Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT step, state FROM organizations.provisioning_runs WHERE organization_id = @o", c);
        cmd.Parameters.AddWithValue("o", organization);
        await using var r = await cmd.ExecuteReaderAsync();
        var steps = new Dictionary<string, string>();
        while (await r.ReadAsync())
        {
            steps[r.GetString(0)] = r.GetString(1);
        }

        return steps;
    }

    private async Task<string> ScalarAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private static async Task<Guid> CreateAsync(ServiceProvider sp)
    {
        var slug = "prov-" + Guid.NewGuid().ToString("N")[..10];
        await using var scope = sp.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Provisioned", slug, $"{slug}.auth.localhost", null, "owner@example.test"));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        return created.Value.Id;
    }

    private static async Task DrainAsync(ServiceProvider sp)
    {
        var dispatcher = Dispatcher(sp);
        for (var pass = 0; pass < 6; pass++)
        {
            await dispatcher.RunOnceAsync(50, default);
        }
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-03")]
    public async Task A_new_organization_gets_its_keys_and_defaults_reported_and_goes_active_only_when_the_last_step_is_done()
    {
        await using var sp = Services();
        var organization = await CreateAsync(sp);
        Assert.Equal("Provisioning", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", organization));

        await DrainAsync(sp);

        var steps = await StepsAsync(organization);
        Assert.Equal("Done", steps["keys"]);
        Assert.Equal("Done", steps["rbac-defaults"]);
        Assert.Equal("Done", steps["notifications-defaults"]);
        Assert.NotEqual("Done", steps.GetValueOrDefault("console-client", "Pending")); // nobody reports it yet
        Assert.Equal("Provisioning", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", organization)); // not served without every step
        Assert.Equal("3", await ScalarAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o AND state = 'Active'", organization)); // an ES256 and an RS256 signing key, and an encryption key

        // The last step, reported the way its owner will report it: the same event, the same saga.
        await using (var scope = sp.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IOrganizationEventPublisher>().PublishAsync(
                EventEnvelope.Create(OrganizationEventTypes.ProvisioningStepCompleted, new Synvro.BuildingBlocks.Organizations.OrganizationId(organization), "it", new EventActor("system", null), new OrganizationProvisioningStepCompleted(organization, "console-client"), new Clock()),
                default);
        }

        await DrainAsync(sp);
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", organization));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND state <> 'Dispatched' AND type IN ('organization.created', 'organization.provisioning_step_completed')", organization));
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-03")]
    public async Task With_openbao_down_the_keys_step_is_retried_and_the_organization_never_becomes_active_without_keys()
    {
        await using var down = Services(openBao: "http://127.0.0.1:1");
        var organization = await CreateAsync(down);

        await DrainAsync(down);

        var steps = await StepsAsync(organization);
        Assert.NotEqual("Done", steps.GetValueOrDefault("keys", "Pending"));
        Assert.Equal("Provisioning", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", organization));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM keys.key_versions WHERE organization_id = @o", organization));
        Assert.True(long.Parse(await ScalarAsync("SELECT attempts FROM core.outbox_messages WHERE organization_id = @o AND type = 'organization.created'", organization), System.Globalization.CultureInfo.InvariantCulture) >= 1);
    }
}
