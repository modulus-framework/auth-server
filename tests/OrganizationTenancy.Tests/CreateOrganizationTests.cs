using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class CreateOrganizationTests
{
    private sealed class FakeOutbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];

        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct)
        {
            Events.Add(envelope);
            return Task.CompletedTask;
        }
    }

    private sealed class Journal
    {
        public List<string> Steps { get; } = [];

        public List<AuditRecord> Audit { get; } = [];
    }

    private sealed class FakeUnitOfWork(Journal j) : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) { j.Steps.Add("begin"); return Task.CompletedTask; }

        public Task CommitAsync(CancellationToken ct) { j.Steps.Add("commit"); return Task.CompletedTask; }

        public Task RollbackAsync(CancellationToken ct) { j.Steps.Add("rollback"); return Task.CompletedTask; }
    }

    private sealed class FakeAudit(Journal j) : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct) { j.Audit.Add(record); return Task.CompletedTask; }
    }

    private sealed class Permission(bool allowed) : IPermissionAuthorizer
    {
        public string? Asked { get; private set; }

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) { Asked = permission; return Task.FromResult(allowed); }
    }

    private sealed class Actor : ICurrentActor
    {
        public EventActor Actor_ { get; } = new("platform_admin", Guid.Parse("11111111-1111-7111-8111-111111111111"));

        EventActor ICurrentActor.Actor => Actor_;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-1";
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Harness
    {
        public InMemoryOrganizationRepository Repository { get; } = new();

        public FakeOutbox Outbox { get; } = new();

        public Journal Journal { get; } = new();

        public Permission Permission { get; }

        public ICommandBus Bus { get; }

        public Harness(bool allowed = true)
        {
            Permission = new Permission(allowed);
            var services = new ServiceCollection();
            services.AddSynvroCommands();
            services.AddSingleton<IPermissionAuthorizer>(Permission);
            services.AddSingleton<IOrganizationRepository>(Repository);
            services.AddSingleton<IEventOutbox>(Outbox);
            services.AddSingleton(Journal);
            services.AddScoped<IUnitOfWork, FakeUnitOfWork>();
            services.AddScoped<IAuditWriter, FakeAudit>();
            services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
            services.AddSingleton<ICurrentActor, Actor>();
            services.AddSingleton<ICorrelationContext, Correlation>();
            services.AddSingleton<IClock, FixedClock>();
            services.AddScoped<ICommandHandler<CreateOrganizationCommand, OrganizationDto>, CreateOrganizationHandler>();
            Bus = services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ICommandBus>();
        }
    }

    // --- FR-RLM-001: happy path persists the organization in Provisioning, queues the two events and writes the audit record in the same unit of work.
    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task Creating_an_organization_persists_it_in_Provisioning_queues_events_and_audits_in_the_same_unit_of_work()
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new CreateOrganizationCommand("Acme", "acme", "acme.auth.localhost", null, "owner@example.test"));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal("Provisioning", result.Value.Status);
        Assert.Equal("https://acme.auth.localhost/", result.Value.Issuer);
        Assert.Single(h.Repository.Added);
        Assert.Equal([OrganizationEventTypes.Created, OrganizationEventTypes.ProvisioningRequested], h.Outbox.Events.Select(e => e.Type));
        Assert.All(h.Outbox.Events, e => Assert.Equal(h.Repository.Added[0].Id, e.OrganizationId));
        Assert.Equal(["begin", "commit"], h.Journal.Steps);
        Assert.Equal("organization.create", Assert.Single(h.Journal.Audit).Action);
        Assert.Equal("organization.create", h.Permission.Asked);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task Creating_without_the_permission_is_denied_and_nothing_is_persisted()
    {
        var h = new Harness(allowed: false);

        var result = await h.Bus.SendAsync(new CreateOrganizationCommand("Acme", "acme", "acme.auth.localhost", null, "owner@example.test"));

        Assert.Equal("authz.denied", result.Error.Code);
        Assert.Empty(h.Repository.Added);
        Assert.Empty(h.Outbox.Events);
        Assert.Empty(h.Journal.Steps);
    }

    // --- AS-RLM-01: a reserved slug gives 422 organization.slug_reserved and nothing is persisted (and no audit, no events).
    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-01")]
    public async Task A_reserved_slug_is_refused_with_422_and_nothing_is_persisted()
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new CreateOrganizationCommand("Admin", "admin", "admin.auth.localhost", null, "owner@example.test"));

        Assert.Equal("organization.slug_reserved", result.Error.Code);
        Assert.Equal(ErrorKind.Validation, result.Error.Kind);
        Assert.Empty(h.Repository.Added);
        Assert.Empty(h.Outbox.Events);
        Assert.Empty(h.Journal.Audit);
        Assert.Contains("rollback", h.Journal.Steps);
    }

    // --- AS-RLM-02: a hostname already bound to another organization, or a tombstoned slug, gives 409 with a stable code.
    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-02")]
    public async Task A_hostname_bound_to_another_organization_is_refused_with_409()
    {
        var h = new Harness();
        await h.Bus.SendAsync(new CreateOrganizationCommand("Acme", "acme", "login.example.com", null, "owner@example.test"));

        var result = await h.Bus.SendAsync(new CreateOrganizationCommand("Other", "other", "LOGIN.example.com", null, "owner@example.test"));

        Assert.Equal("organization.hostname_taken", result.Error.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
        Assert.Single(h.Repository.Added);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-02")]
    public async Task A_tombstoned_slug_and_a_duplicate_slug_are_refused_with_409()
    {
        var h = new Harness();
        h.Repository.TombstonedSlugs.Add("gone");
        await h.Bus.SendAsync(new CreateOrganizationCommand("Acme", "acme", "acme.example.com", null, "owner@example.test"));

        var tombstoned = await h.Bus.SendAsync(new CreateOrganizationCommand("Gone", "gone", "gone.example.com", null, "owner@example.test"));
        var duplicate = await h.Bus.SendAsync(new CreateOrganizationCommand("Acme 2", "acme", "acme2.example.com", null, "owner@example.test"));

        Assert.Equal("organization.slug_taken", tombstoned.Error.Code);
        Assert.Equal("organization.slug_taken", duplicate.Error.Code);
        Assert.Equal(ErrorKind.Conflict, tombstoned.Error.Kind);
        Assert.Single(h.Repository.Added);
    }

    // --- AS-RLM-04: the same request replayed with the same Idempotency-Key creates one organization.
    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-04")]
    public async Task The_same_request_with_the_same_idempotency_key_creates_one_organization_and_returns_the_same_response()
    {
        var h = new Harness();
        var command = new CreateOrganizationCommand("Acme", "acme", "acme.auth.localhost", "key-1", "owner@example.test");

        var first = await h.Bus.SendAsync(command);
        var replay = await h.Bus.SendAsync(command);
        var conflicting = await h.Bus.SendAsync(command with { Slug = "acme-two", PrimaryHostname = "two.auth.localhost" });

        Assert.Equal(first.Value.Id, replay.Value.Id);
        Assert.Single(h.Repository.Added);
        Assert.Equal("idempotency.key_reuse", conflicting.Error.Code);
    }

    // Constitution I: the command carries no organization id; the id is generated server side.
    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public void The_create_command_has_no_organization_id_field()
    {
        var names = typeof(CreateOrganizationCommand).GetProperties().Select(p => p.Name);

        Assert.DoesNotContain(names, n => n.Contains("OrganizationId", StringComparison.OrdinalIgnoreCase) || n == "Id");
    }
}
