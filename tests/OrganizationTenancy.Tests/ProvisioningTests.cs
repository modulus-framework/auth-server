using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Provisioning;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class ProvisioningTests
{
    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];

        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct) { Events.Add(envelope); return Task.CompletedTask; }
    }

    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Audit : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Allow : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(permission == "organization.provision");
    }

    private sealed class Actor(string type) : ICurrentActor
    {
        public EventActor Actor_ { get; } = new(type, Guid.Empty);

        EventActor ICurrentActor.Actor => Actor_;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-3";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class NoDirectory : IOrganizationDirectory
    {
        public Task<ResolvedOrganization?> FindByHostnameAsync(string hostname, CancellationToken ct) => Task.FromResult<ResolvedOrganization?>(null);
    }

    private sealed class Harness
    {
        public Harness(string actorType = "system")
        {
            var services = new ServiceCollection();
            services.AddSynvroCommands();
            services.AddSingleton<IPermissionAuthorizer, Allow>();
            services.AddSingleton<IOrganizationRepository>(Repository);
            services.AddSingleton<IEventOutbox>(Outbox);
            services.AddScoped<IUnitOfWork, Uow>();
            services.AddScoped<IAuditWriter, Audit>();
            services.AddSingleton<ICurrentActor>(new Actor(actorType));
            services.AddSingleton<ICorrelationContext, Correlation>();
            services.AddSingleton<IClock, Clock>();
            services.AddSingleton<IOrganizationDirectory, NoDirectory>();
            services.AddSingleton<OrganizationResolver>();
            services.AddScoped<ICommandHandler<CompleteProvisioningStepCommand, ProvisioningOutcome>, CompleteProvisioningStepHandler>();
            services.AddScoped<ICommandHandler<FailProvisioningStepCommand, ProvisioningOutcome>, FailProvisioningStepHandler>();
            Bus = services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ICommandBus>();
        }

        private static readonly string[] ExternalSteps = ["keys", "rbac-defaults", "console-client", "notifications-defaults"];

        public InMemoryOrganizationRepository Repository { get; } = new();

        public Outbox Outbox { get; } = new();

        public ICommandBus Bus { get; }

        public Organization Seed()
        {
            var o = Organization.Create(OrganizationId.New(), "Acme", "acme", "acme.auth.localhost", _ => false, new Clock().UtcNow, null).Value;
            Repository.AddAsync(o, default).GetAwaiter().GetResult();
            return o;
        }

        public async Task CompleteAllExceptAsync(Organization o, params string[] skip)
        {
            foreach (var step in ExternalSteps.Except(skip))
            {
                Assert.True((await Bus.SendAsync(new CompleteProvisioningStepCommand(o.Id.Value, step))).IsSuccess);
            }
        }
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    public async Task The_organization_becomes_Active_only_after_every_step_is_done()
    {
        var h = new Harness();
        var o = h.Seed();

        await h.CompleteAllExceptAsync(o, "notifications-defaults");
        Assert.Equal(OrganizationStatus.Provisioning, o.Status);

        var last = await h.Bus.SendAsync(new CompleteProvisioningStepCommand(o.Id.Value, "notifications-defaults"));

        Assert.Equal(ProvisioningState.Active, last.Value.State);
        Assert.Equal(OrganizationStatus.Active, o.Status);
        Assert.All(h.Repository.Steps.Values, s => Assert.Equal(ProvisioningStepState.Done, s.State));
        var evt = Assert.Single(h.Outbox.Events);
        Assert.Equal(OrganizationEventTypes.StatusChanged, evt.Type);
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    public async Task Completing_a_step_twice_or_after_activation_changes_nothing()
    {
        var h = new Harness();
        var o = h.Seed();
        await h.CompleteAllExceptAsync(o);
        var events = h.Outbox.Events.Count;

        var again = await h.Bus.SendAsync(new CompleteProvisioningStepCommand(o.Id.Value, "keys"));

        Assert.True(again.IsSuccess);
        Assert.Equal(ProvisioningState.Active, again.Value.State);
        Assert.Equal(events, h.Outbox.Events.Count);
    }

    [Theory]
    [Trait("FR", "FR-RLM-002")]
    [InlineData("activate")]
    [InlineData("hostname")]
    [InlineData("nonsense")]
    [InlineData("")]
    public async Task Only_the_steps_other_modules_own_can_be_reported(string step)
    {
        var h = new Harness();
        var o = h.Seed();

        var result = await h.Bus.SendAsync(new CompleteProvisioningStepCommand(o.Id.Value, step));

        Assert.Equal("organization.provisioning_step_invalid", result.Error.Code);
        Assert.Equal(OrganizationStatus.Provisioning, o.Status);
    }

    // AS-RLM-03: a failing keys step is retried; the organization stays in Provisioning and never becomes Active with missing keys.
    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-03")]
    public async Task A_failed_step_is_retried_and_the_organization_never_becomes_Active_without_it()
    {
        var h = new Harness();
        var o = h.Seed();
        await h.CompleteAllExceptAsync(o, "keys");

        var failed = await h.Bus.SendAsync(new FailProvisioningStepCommand(o.Id.Value, "keys", "kms unavailable"));

        Assert.Equal(ProvisioningState.Retrying, failed.Value.State);
        Assert.Equal(OrganizationStatus.Provisioning, o.Status);
        Assert.Equal(OrganizationEventTypes.ProvisioningRequested, h.Outbox.Events[^1].Type);

        var recovered = await h.Bus.SendAsync(new CompleteProvisioningStepCommand(o.Id.Value, "keys"));

        Assert.Equal(ProvisioningState.Active, recovered.Value.State);
    }

    // AS-RLM-03: after the maximum number of attempts the saga compensates: no organization, domain or run rows remain, and the modules are told what to undo.
    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-03")]
    public async Task After_the_maximum_attempts_the_saga_compensates_and_leaves_no_orphan_rows()
    {
        var h = new Harness();
        var o = h.Seed();
        await h.Bus.SendAsync(new CompleteProvisioningStepCommand(o.Id.Value, "rbac-defaults"));

        ProvisioningOutcome? last = null;
        for (var i = 0; i < ProvisioningPlan.MaxAttempts; i++)
        {
            last = (await h.Bus.SendAsync(new FailProvisioningStepCommand(o.Id.Value, "keys", "kms unavailable"))).Value;
        }

        Assert.Equal(ProvisioningState.Compensated, last!.State);
        Assert.Empty(h.Repository.Items);
        Assert.Empty(h.Repository.Steps);
        Assert.Empty(h.Repository.Tombstones);
        var failure = h.Outbox.Events.Last(e => e.Type == OrganizationEventTypes.ProvisioningFailed);
        Assert.NotNull(failure);
        Assert.DoesNotContain(h.Outbox.Events, e => e.Type == OrganizationEventTypes.StatusChanged);
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    public async Task Provisioning_commands_for_unknown_or_already_active_organizations_are_safe()
    {
        var h = new Harness();

        var unknown = await h.Bus.SendAsync(new CompleteProvisioningStepCommand(Guid.NewGuid(), "keys"));
        Assert.Equal(ErrorKind.NotFound, unknown.Error.Kind);

        var o = h.Seed();
        await h.CompleteAllExceptAsync(o);
        var failAfterActive = await h.Bus.SendAsync(new FailProvisioningStepCommand(o.Id.Value, "keys", "late failure"));
        Assert.Equal(ProvisioningState.Active, failAfterActive.Value.State);
        Assert.Equal(OrganizationStatus.Active, o.Status);
    }

    // System commands have no catalogue permission: only the platform itself (actor type system) may issue them, never a user.
    [Fact]
    [Trait("FR", "FR-RLM-002")]
    public async Task A_user_cannot_run_a_system_command()
    {
        var h = new Harness(actorType: "platform_admin");
        var o = h.Seed();

        var result = await h.Bus.SendAsync(new CompleteProvisioningStepCommand(o.Id.Value, "keys"));

        Assert.Equal("authz.denied", result.Error.Code);
        Assert.Equal(OrganizationStatus.Provisioning, o.Status);
        Assert.Equal(ProvisioningStepState.Pending, h.Repository.Steps[(o.Id.Value, "keys")].State);
    }
}
