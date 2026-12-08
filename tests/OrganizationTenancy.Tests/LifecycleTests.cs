using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class LifecycleTests
{
    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];

        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct) { Events.Add(envelope); return Task.CompletedTask; }
    }

    private sealed class Journal
    {
        public List<string> Steps { get; } = [];

        public List<AuditRecord> Audit { get; } = [];
    }

    private sealed class Uow(Journal j) : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) { j.Steps.Add("begin"); return Task.CompletedTask; }

        public Task CommitAsync(CancellationToken ct) { j.Steps.Add("commit"); return Task.CompletedTask; }

        public Task RollbackAsync(CancellationToken ct) { j.Steps.Add("rollback"); return Task.CompletedTask; }
    }

    private sealed class Audit(Journal j) : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct) { j.Audit.Add(record); return Task.CompletedTask; }
    }

    private sealed class Permissions(HashSet<string> allowed) : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(allowed.Contains(permission));
    }

    private sealed class StepUp(bool satisfied) : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(satisfied);
    }

    private sealed class Actor : ICurrentActor
    {
        public EventActor Actor_ { get; } = new("system", Guid.Parse("11111111-1111-7111-8111-111111111111"));

        EventActor ICurrentActor.Actor => Actor_;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-2";
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class RepoDirectory(InMemoryOrganizationRepository repo) : IOrganizationDirectory
    {
        public Task<ResolvedOrganization?> FindByHostnameAsync(string hostname, CancellationToken ct)
        {
            var o = repo.Items.Values.FirstOrDefault(x => x.PrimaryHostname.Value == hostname);
            return Task.FromResult(o is null ? null : new ResolvedOrganization(o.Id.Value, o.Slug.Value, o.Issuer.ToString(), o.Status.ToString()));
        }
    }

    private sealed class NoPlatform : IOwnerRecoveryParties
    {
        public Task<Guid?> PlatformOrganizationIdAsync(CancellationToken ct) => Task.FromResult<Guid?>(null);

        public Task<bool> OrganizationExistsAsync(Guid organizationId, CancellationToken ct) => Task.FromResult(true);
    }

    /// <summary>Records what suspension signs out, in the order it happens against the journal (AS-RLM-50).</summary>
    private sealed class SignOuts(Journal journal) : Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut, Synvro.Modules.Protocol.Contracts.ITenantTokenSignOut
    {
        public List<Guid> Sessions { get; } = [];

        public List<Guid> Tokens { get; } = [];

        public Task<int> SignOutAllAsync(Guid organizationId, CancellationToken cancellationToken)
        {
            Sessions.Add(organizationId);
            journal.Steps.Add("sign-out");
            return Task.FromResult(1);
        }

        public Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken)
        {
            Tokens.Add(organizationId);
            journal.Steps.Add("queue-logouts");
            return Task.FromResult(1);
        }
    }

    private sealed class Verifier : IErasureVerifier
    {
        public List<string> Outstanding { get; } = [];

        public Task<IReadOnlyList<string>> OutstandingAsync(Guid organizationId, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Outstanding);
    }

    private sealed class Harness
    {
        public Harness(bool stepUp = true, params string[] permissions)
        {
            Permissions = permissions.Length == 0
                ? ["organization.suspend", "organization.archive", "organization.delete", "organization.restore"]
                : [.. permissions];
            var services = new ServiceCollection();
            services.AddSynvroCommands();
            services.AddSingleton<IPermissionAuthorizer>(new Permissions(Permissions));
            services.AddSingleton<IStepUpVerifier>(new StepUp(stepUp));
            services.AddSingleton<IOrganizationRepository>(Repository);
            services.AddSingleton<IEventOutbox>(Outbox);
            services.AddSingleton(Journal);
            services.AddSingleton<IClock>(Clock);
            services.AddScoped<IUnitOfWork, Uow>();
            services.AddScoped<IAuditWriter, Audit>();
            services.AddSingleton<ICurrentActor, Actor>();
            services.AddSingleton<ICorrelationContext, Correlation>();
            services.AddSingleton<IOrganizationDirectory>(new RepoDirectory(Repository));
            services.AddSingleton<OrganizationResolver>();
            services.AddSingleton(new OrganizationLifecycleOptions());
            // No recovery is open here; ending one on a state change is tested on PostgreSQL (OwnerRecoveryCommandTests).
            services.AddSingleton<IOwnerRecoveryRepository, InMemoryOwnerRecoveryRepository>();
            services.AddSingleton<IOwnerRecoveryParties, NoPlatform>();
            services.AddScoped<OwnerRecoveryStateChange>();
            services.AddScoped<ICommandHandler<TransitionOrganizationCommand, OrganizationDto>, TransitionOrganizationHandler>();
            services.AddSingleton<Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut>(SignOuts);
            services.AddSingleton<Synvro.Modules.Protocol.Contracts.ITenantTokenSignOut>(SignOuts);
            services.AddSingleton<IErasureVerifier>(Verifier);
            services.AddScoped<ICommandHandler<CompleteErasureCommand, ErasureCompletion>, CompleteErasureHandler>();
            Provider = services.BuildServiceProvider();
            var provider = Provider;
            Resolver = provider.GetRequiredService<OrganizationResolver>();
            Bus = provider.CreateScope().ServiceProvider.GetRequiredService<ICommandBus>();
        }

        public HashSet<string> Permissions { get; }

        public IServiceProvider Provider { get; private set; } = null!;

        public Verifier Verifier { get; } = new();

        public SignOuts SignOuts => _signOuts ??= new SignOuts(Journal);

        private SignOuts? _signOuts;

        public InMemoryOrganizationRepository Repository { get; } = new();

        public Outbox Outbox { get; } = new();

        public Journal Journal { get; } = new();

        public MutableClock Clock { get; } = new();

        public OrganizationResolver Resolver { get; }

        public ICommandBus Bus { get; }

        public Organization Seed(OrganizationStatus status, string slug = "acme")
        {
            var o = Organization.Create(OrganizationId.New(), "Acme", slug, $"{slug}.auth.localhost", _ => false, Clock.UtcNow, null).Value;
            o.CompleteProvisioning(Clock.UtcNow);
            if (status >= OrganizationStatus.Suspended) { o.Suspend("seed", Clock.UtcNow); }
            if (status >= OrganizationStatus.Archived) { o.Archive("seed", Clock.UtcNow); }
            if (status >= OrganizationStatus.PendingDeletion) { o.RequestDeletion("seed", Clock.UtcNow, 30); }
            Repository.Items[o.Id.Value] = o;
            return o;
        }
    }

    // AS-RLM-05: suspend with reason after step-up → status changes, audit written, event queued, resolution refuses (cache invalidated), re-activation resumes.
    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-05")]
    public async Task Suspending_an_active_organization_audits_queues_the_event_and_stops_serving_traffic_immediately()
    {
        var h = new Harness();
        var o = h.Seed(OrganizationStatus.Active);
        Assert.Equal(ResolutionKind.Resolved, (await h.Resolver.ResolveAsync(o.PrimaryHostname.Value, default)).Kind);

        var result = await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Suspend, "abuse report 4711"));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal("Suspended", result.Value.Status);
        Assert.Equal(1, h.Repository.Updates);
        var evt = Assert.Single(h.Outbox.Events);
        Assert.Equal(OrganizationEventTypes.StatusChanged, evt.Type);
        Assert.Equal("organization.suspend", Assert.Single(h.Journal.Audit).Action);
        Assert.Equal(["begin", "sign-out", "queue-logouts", "commit"], h.Journal.Steps);
        Assert.Equal(ResolutionKind.NotServing, (await h.Resolver.ResolveAsync(o.PrimaryHostname.Value, default)).Kind);

        var back = await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Activate, "resolved"));

        Assert.Equal("Active", back.Value.Status);
        Assert.Equal(ResolutionKind.Resolved, (await h.Resolver.ResolveAsync(o.PrimaryHostname.Value, default)).Kind);
    }

    // AS-RLM-50: suspension signs everyone out first, before the status is stored; a refused suspension signs nobody out; activation does not sign out.
    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-50")]
    public async Task Suspending_signs_everyone_out_before_the_status_is_stored()
    {
        var h = new Harness();
        var o = h.Seed(OrganizationStatus.Active);

        var result = await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Suspend, "abuse report 4711"));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal([o.Id.Value], h.SignOuts.Sessions);
        Assert.Equal([o.Id.Value], h.SignOuts.Tokens);
        Assert.Equal(["begin", "sign-out", "queue-logouts", "commit"], h.Journal.Steps);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-50")]
    public async Task A_refused_suspension_signs_nobody_out_and_activation_does_not()
    {
        var h = new Harness();
        var o = h.Seed(OrganizationStatus.Active);

        var noReason = await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Suspend, " "));
        Assert.Equal("organization.reason_required", noReason.Error.Code);
        var platform = h.Seed(OrganizationStatus.Active, "platform");
        Assert.Equal("organization.platform_protected", (await h.Bus.SendAsync(new TransitionOrganizationCommand(platform.Id.Value, OrganizationAction.Suspend, "no"))).Error.Code);
        Assert.Empty(h.SignOuts.Sessions);
        Assert.Empty(h.SignOuts.Tokens);

        Assert.True((await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Suspend, "abuse"))).IsSuccess);
        h.SignOuts.Sessions.Clear();
        h.SignOuts.Tokens.Clear();
        Assert.True((await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Activate, "resolved"))).IsSuccess);
        Assert.Empty(h.SignOuts.Sessions);
        Assert.Empty(h.SignOuts.Tokens);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public async Task Every_transition_needs_a_reason_and_a_step_up_and_changes_nothing_otherwise()
    {
        var noReason = new Harness();
        var o1 = noReason.Seed(OrganizationStatus.Active);
        var withoutReason = await noReason.Bus.SendAsync(new TransitionOrganizationCommand(o1.Id.Value, OrganizationAction.Suspend, " "));
        Assert.Equal("organization.reason_required", withoutReason.Error.Code);
        Assert.Equal(OrganizationStatus.Active, o1.Status);
        Assert.Equal(0, noReason.Repository.Updates);
        Assert.Empty(noReason.Outbox.Events);
        Assert.Empty(noReason.Journal.Audit);

        var noStepUp = new Harness(stepUp: false);
        var o2 = noStepUp.Seed(OrganizationStatus.Active);
        var denied = await noStepUp.Bus.SendAsync(new TransitionOrganizationCommand(o2.Id.Value, OrganizationAction.Suspend, "why"));
        Assert.Equal("auth.step_up_required", denied.Error.Code);
        Assert.Equal(OrganizationStatus.Active, o2.Status);
        Assert.Empty(noStepUp.Journal.Steps);
    }

    [Theory]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-17")]
    [InlineData(OrganizationStatus.Active, OrganizationAction.Suspend)]
    [InlineData(OrganizationStatus.Suspended, OrganizationAction.Archive)]
    [InlineData(OrganizationStatus.Archived, OrganizationAction.Delete)]
    public async Task The_platform_organization_cannot_be_suspended_archived_or_deleted(OrganizationStatus status, OrganizationAction action)
    {
        var h = new Harness();
        var platform = h.Seed(status, "platform");

        var result = await h.Bus.SendAsync(new TransitionOrganizationCommand(platform.Id.Value, action, "looks harmless"));

        Assert.Equal("organization.platform_protected", result.Error.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
        Assert.Equal(status, platform.Status);
        Assert.Equal(0, h.Repository.Updates);
        Assert.Empty(h.Outbox.Events);
        Assert.Empty(h.Journal.Audit);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-17")]
    public async Task A_platform_organization_that_was_suspended_before_can_still_be_activated()
    {
        var h = new Harness();
        var platform = h.Seed(OrganizationStatus.Suspended, "platform");

        var result = await h.Bus.SendAsync(new TransitionOrganizationCommand(platform.Id.Value, OrganizationAction.Activate, "recover"));

        Assert.True(result.IsSuccess);
    }

    // AS-RLM-06: an organization admin (no platform permission) cannot delete any organization.
    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-06")]
    public async Task A_caller_without_the_platform_permission_is_refused_403()
    {
        var h = new Harness(true, "organization.read");
        var o = h.Seed(OrganizationStatus.Archived);

        var result = await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Delete, "cleanup"));

        Assert.Equal("authz.denied", result.Error.Code);
        Assert.Equal(ErrorKind.Forbidden, result.Error.Kind);
        Assert.Equal(OrganizationStatus.Archived, o.Status);
    }

    [Theory]
    [Trait("FR", "FR-RLM-003")]
    [InlineData(OrganizationAction.Suspend, "organization.suspend")]
    [InlineData(OrganizationAction.Activate, "organization.suspend")]
    [InlineData(OrganizationAction.Archive, "organization.archive")]
    [InlineData(OrganizationAction.Delete, "organization.delete")]
    [InlineData(OrganizationAction.Restore, "organization.restore")]
    public void Each_action_has_its_own_permission_and_audit_action(OrganizationAction action, string expected)
    {
        var command = new TransitionOrganizationCommand(Guid.NewGuid(), action, "r");

        Assert.Equal(expected, ((IPermissionGuarded)command).Permission);
        Assert.Equal($"organization.{action.ToString().ToLowerInvariant()}", ((IAuditedCommand)command).AuditAction);
        Assert.IsAssignableFrom<IRequiresStepUp>(command);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public async Task An_unknown_organization_is_404_and_an_invalid_transition_is_409()
    {
        var h = new Harness();
        var missing = await h.Bus.SendAsync(new TransitionOrganizationCommand(Guid.NewGuid(), OrganizationAction.Suspend, "r"));
        Assert.Equal(ErrorKind.NotFound, missing.Error.Kind);

        var o = h.Seed(OrganizationStatus.Active);
        var invalid = await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Delete, "r"));
        Assert.Equal("organization.invalid_transition", invalid.Error.Code);
        Assert.Equal(ErrorKind.Conflict, invalid.Error.Kind);
        Assert.Empty(h.Outbox.Events);
    }

    // Deleting schedules the hard delete after the grace period; restore within the grace period brings it back to Archived.
    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public async Task Delete_schedules_the_hard_delete_after_the_grace_period_and_restore_cancels_it()
    {
        var h = new Harness();
        var o = h.Seed(OrganizationStatus.Archived);

        var deleted = await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Delete, "customer left"));

        Assert.Equal("PendingDeletion", deleted.Value.Status);
        Assert.Equal(h.Clock.UtcNow.AddDays(30), o.DeleteAfter);

        var restored = await h.Bus.SendAsync(new TransitionOrganizationCommand(o.Id.Value, OrganizationAction.Restore, "mistake"));

        Assert.Equal("Archived", restored.Value.Status);
        Assert.Null(o.DeleteAfter);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public void The_command_has_no_organization_id_in_the_body_only_the_target_in_the_route()
    {
        // The target id comes from the route (platform command); the organization context is never taken from a body (Constitution I).
        Assert.Equal(typeof(Guid), typeof(TransitionOrganizationCommand).GetProperty(nameof(TransitionOrganizationCommand.TargetOrganizationId))!.PropertyType);
        Assert.IsNotAssignableFrom<IOrganizationScopedCommand>(new TransitionOrganizationCommand(Guid.NewGuid(), OrganizationAction.Suspend, "r"));
    }

    // AS-RLM-07 and FR-RLM-010 (5): completing a started erasure removes the organization, leaves a tombstone, reserves the slug and announces the deletion.
    [Fact]
    [Trait("FR", "FR-RLM-010")]
    [Trait("AS", "AS-RLM-07")]
    public async Task Completing_a_started_erasure_leaves_a_tombstone_and_publishes_organization_deleted()
    {
        var h = new Harness();
        var o = h.Seed(OrganizationStatus.PendingDeletion);
        h.Clock.UtcNow = h.Clock.UtcNow.AddDays(31);
        Assert.True(o.StartErasure(h.Clock.UtcNow).IsSuccess);

        var result = await h.Bus.SendAsync(new CompleteErasureCommand(o.Id.Value));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.False(h.Repository.Items.ContainsKey(o.Id.Value));
        var tombstone = Assert.Single(h.Repository.Tombstones);
        Assert.Equal(h.Clock.UtcNow.AddDays(365), tombstone.ReservedUntil);
        Assert.Equal(OrganizationEventTypes.Deleted, Assert.Single(h.Outbox.Events).Type);
        Assert.Contains("organization.erasure.complete", h.Journal.Audit.Select(a => a.Action));
    }

    [Fact]
    [Trait("FR", "FR-RLM-010")]
    [Trait("AS", "AS-RLM-39")]
    public async Task Nothing_is_deleted_while_the_check_finds_something_outstanding_or_before_a_start()
    {
        var h = new Harness();
        var started = h.Seed(OrganizationStatus.PendingDeletion, "started");
        var waiting = h.Seed(OrganizationStatus.PendingDeletion, "waiting");
        var active = h.Seed(OrganizationStatus.Active, "live");
        h.Clock.UtcNow = h.Clock.UtcNow.AddDays(31);
        Assert.True(started.StartErasure(h.Clock.UtcNow).IsSuccess);

        var notStarted = await h.Bus.SendAsync(new CompleteErasureCommand(waiting.Id.Value));
        var wrongState = await h.Bus.SendAsync(new CompleteErasureCommand(active.Id.Value));
        h.Verifier.Outstanding.Add("the step openbao-keys is not complete");
        var outstanding = await h.Bus.SendAsync(new CompleteErasureCommand(started.Id.Value));

        Assert.Equal("organization.erasure_not_started", notStarted.Error.Code);
        Assert.Equal("organization.invalid_transition", wrongState.Error.Code);
        Assert.Equal("organization.erasure_incomplete", outstanding.Error.Code);
        Assert.Contains("openbao-keys", outstanding.Error.Message, StringComparison.Ordinal);
        Assert.Equal(3, h.Repository.Items.Count);
        Assert.Empty(h.Repository.Tombstones);
        Assert.Empty(h.Outbox.Events);
    }
}
