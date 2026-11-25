using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Tests;

/// <summary>FR-RLM-001 (owner decision 2026-11-25): a normal organization names its owner's address; until someone accepts, it can be resent or replaced (AS-RLM-15, AS-RLM-16).</summary>
public class OwnerInvitationTests
{
    private const string Address = "owner-canary@customer.example";

    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];

        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct)
        {
            Events.Add(envelope);
            return Task.CompletedTask;
        }
    }

    private sealed class Audit : IAuditWriter
    {
        public List<AuditRecord> Records { get; } = [];

        public Task WriteAsync(AuditRecord record, CancellationToken ct)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Permission : IPermissionAuthorizer
    {
        public bool Allowed { get; set; } = true;

        public List<string> Asked { get; } = [];

        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct)
        {
            Asked.Add(permission);
            return Task.FromResult(Allowed);
        }
    }

    private sealed class StepUp : IStepUpVerifier
    {
        public bool Satisfied { get; set; } = true;

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(Satisfied);
    }

    private sealed class Actor : ICurrentActor
    {
        EventActor ICurrentActor.Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-owner";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Harness
    {
        public InMemoryOrganizationRepository Repository { get; } = new();

        public Outbox Outbox { get; } = new();

        public Audit Audit { get; } = new();

        public Permission Permission { get; } = new();

        public StepUp StepUp { get; } = new();

        public ICommandBus Bus { get; }

        public Harness()
        {
            var s = new ServiceCollection();
            s.AddSynvroCommands();
            s.AddSingleton<IPermissionAuthorizer>(Permission);
            s.AddSingleton<IStepUpVerifier>(StepUp);
            s.AddSingleton<IOrganizationRepository>(Repository);
            s.AddSingleton<IEventOutbox>(Outbox);
            s.AddSingleton<IAuditWriter>(Audit);
            s.AddScoped<IUnitOfWork, Uow>();
            s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
            s.AddSingleton<ICurrentActor, Actor>();
            s.AddSingleton<ICorrelationContext, Correlation>();
            s.AddSingleton<IClock, Clock>();
            s.AddScoped<ICommandHandler<CreateOrganizationCommand, OrganizationDto>, CreateOrganizationHandler>();
            s.AddScoped<ICommandHandler<ResendOwnerInvitationCommand, OwnerInvitationDto>, ResendOwnerInvitationHandler>();
            s.AddScoped<ICommandHandler<ReplaceOwnerInvitationCommand, OwnerInvitationDto>, ReplaceOwnerInvitationHandler>();
            Bus = s.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ICommandBus>();
        }

        public async Task<Guid> CreateAsync(string email = Address)
        {
            var result = await Bus.SendAsync(new CreateOrganizationCommand("Acme", "acme", "acme.auth.localhost", null, email));
            Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
            return result.Value.Id;
        }

        /// <summary>Everything that leaves the module besides its own store: events, audit records and responses must not carry the address.</summary>
        public string Published() => JsonSerializer.Serialize(new { Outbox.Events, Audit.Records });
    }

    [Theory]
    [InlineData(null, "organization.owner_email_required")]
    [InlineData("  ", "organization.owner_email_required")]
    [InlineData("not-an-address", "organization.owner_email_invalid")]
    [InlineData("two@@signs.example", "organization.owner_email_invalid")]
    [InlineData("with space@customer.example", "organization.owner_email_invalid")]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-15")]
    public async Task A_create_request_without_a_valid_owner_address_is_refused_with_422_and_nothing_is_persisted(string? email, string code)
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new CreateOrganizationCommand("Acme", "acme", "acme.auth.localhost", null, email));

        Assert.Equal(code, result.Error.Code);
        Assert.Equal(ErrorKind.Validation, result.Error.Kind);
        Assert.Empty(h.Repository.Added);
        Assert.Empty(h.Repository.OwnerInvitations);
        Assert.Empty(h.Outbox.Events);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-15")]
    public async Task Creating_records_the_owner_address_and_puts_it_in_no_event_audit_record_or_response()
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new CreateOrganizationCommand("Acme", "acme", "acme.auth.localhost", null, "  " + Address + " "));

        var invitation = h.Repository.OwnerInvitations[result.Value.Id];
        Assert.Equal(Address, invitation.Email);
        Assert.False(invitation.Accepted);
        Assert.NotEqual(Guid.Empty, invitation.RequestId);
        Assert.DoesNotContain("owner-canary", h.Published() + JsonSerializer.Serialize(result.Value), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-15")]
    public async Task The_platform_organization_needs_no_owner_address_because_its_owner_comes_from_setup()
    {
        var h = new Harness();
        var creator = new OrganizationCreator(new CreateOrganizationHandler(h.Repository, h.Outbox, new Clock(), new Actor(), new Correlation()));
        h.Repository.Reserved.Add("platform");

        var result = await creator.CreatePlatformOrganizationAsync("Platform", "platform.auth.localhost", default);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Empty(h.Repository.OwnerInvitations);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task Resending_ends_the_earlier_request_keeps_the_address_and_is_audited_and_announced_by_id_only()
    {
        var h = new Harness();
        var id = await h.CreateAsync();
        var first = h.Repository.OwnerInvitations[id].RequestId;
        h.Outbox.Events.Clear();
        h.Audit.Records.Clear();

        var result = await h.Bus.SendAsync(new ResendOwnerInvitationCommand(id));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal("pending", result.Value.Status);
        Assert.NotEqual(first, h.Repository.OwnerInvitations[id].RequestId);
        Assert.Equal(Address, h.Repository.OwnerInvitations[id].Email);
        var published = Assert.Single(h.Outbox.Events);
        Assert.Equal(OrganizationEventTypes.OwnerInvitationRequested, published.Type);
        Assert.Equal(id, published.OrganizationId!.Value.Value);
        Assert.Equal("organization.owner_invitation.resend", Assert.Single(h.Audit.Records).Action);
        Assert.Equal("organization.create", h.Permission.Asked[^1]);
        Assert.DoesNotContain("owner-canary", h.Published() + JsonSerializer.Serialize(result.Value), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task Replacing_the_address_ends_the_earlier_request_and_is_audited_without_either_address()
    {
        var h = new Harness();
        var id = await h.CreateAsync();
        var first = h.Repository.OwnerInvitations[id].RequestId;
        h.Audit.Records.Clear();

        var result = await h.Bus.SendAsync(new ReplaceOwnerInvitationCommand(id, "replacement-canary@customer.example"));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.NotEqual(first, h.Repository.OwnerInvitations[id].RequestId);
        Assert.Equal("replacement-canary@customer.example", h.Repository.OwnerInvitations[id].Email);
        Assert.Equal("organization.owner_invitation.replace", Assert.Single(h.Audit.Records).Action);
        var published = h.Published() + JsonSerializer.Serialize(result.Value);
        Assert.DoesNotContain("canary", published, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task Replacing_with_an_invalid_address_changes_nothing()
    {
        var h = new Harness();
        var id = await h.CreateAsync();
        var before = h.Repository.OwnerInvitations[id];
        h.Outbox.Events.Clear();

        var result = await h.Bus.SendAsync(new ReplaceOwnerInvitationCommand(id, "nope"));

        Assert.Equal("organization.owner_email_invalid", result.Error.Code);
        Assert.Equal(before, h.Repository.OwnerInvitations[id]);
        Assert.Empty(h.Outbox.Events);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task Replacing_the_address_needs_a_step_up_and_changes_nothing_without_one_while_resending_does_not()
    {
        var h = new Harness();
        var id = await h.CreateAsync();
        var before = h.Repository.OwnerInvitations[id];
        h.Outbox.Events.Clear();
        h.StepUp.Satisfied = false;

        var replace = await h.Bus.SendAsync(new ReplaceOwnerInvitationCommand(id, "intruder@customer.example"));

        Assert.Equal("auth.step_up_required", replace.Error.Code);
        Assert.Equal(ErrorKind.Forbidden, replace.Error.Kind);
        Assert.Equal(before, h.Repository.OwnerInvitations[id]);
        Assert.Empty(h.Outbox.Events);

        var resend = await h.Bus.SendAsync(new ResendOwnerInvitationCommand(id));

        Assert.True(resend.IsSuccess, resend.IsFailure ? resend.Error.Code : null);
        Assert.Equal(Address, h.Repository.OwnerInvitations[id].Email);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task Once_an_owner_has_accepted_both_resend_and_replace_are_refused()
    {
        var h = new Harness();
        var id = await h.CreateAsync();
        h.Repository.OwnerInvitations[id] = new OwnerInvitationState(h.Repository.OwnerInvitations[id].RequestId, null, Accepted: true);
        h.Outbox.Events.Clear();

        var resend = await h.Bus.SendAsync(new ResendOwnerInvitationCommand(id));
        var replace = await h.Bus.SendAsync(new ReplaceOwnerInvitationCommand(id, "late@customer.example"));

        foreach (var result in new[] { resend, replace })
        {
            Assert.Equal("organization.owner_already_accepted", result.Error.Code);
            Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
        }

        Assert.Empty(h.Outbox.Events);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task An_unknown_organization_or_one_without_an_owner_invitation_is_404()
    {
        var h = new Harness();
        var id = await h.CreateAsync();
        h.Repository.OwnerInvitations.Remove(id);

        Assert.Equal("organization.owner_invitation_not_found", (await h.Bus.SendAsync(new ResendOwnerInvitationCommand(id))).Error.Code);
        Assert.Equal("organization.not_found", (await h.Bus.SendAsync(new ResendOwnerInvitationCommand(Guid.CreateVersion7()))).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task An_organization_that_is_neither_provisioning_nor_active_cannot_invite_an_owner()
    {
        var h = new Harness();
        var id = await h.CreateAsync();
        var organization = h.Repository.Items[id];
        Assert.True(organization.CompleteProvisioning(new Clock().UtcNow).IsSuccess);
        Assert.True((await h.Bus.SendAsync(new ResendOwnerInvitationCommand(id))).IsSuccess);
        Assert.True(organization.Suspend("abuse", new Clock().UtcNow).IsSuccess);

        var result = await h.Bus.SendAsync(new ResendOwnerInvitationCommand(id));

        Assert.Equal("organization.invalid_state", result.Error.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-16")]
    public async Task Without_the_permission_to_create_organizations_neither_is_possible()
    {
        var h = new Harness();
        var id = await h.CreateAsync();
        var before = h.Repository.OwnerInvitations[id];
        h.Permission.Allowed = false;

        Assert.Equal("authz.denied", (await h.Bus.SendAsync(new ResendOwnerInvitationCommand(id))).Error.Code);
        Assert.Equal("authz.denied", (await h.Bus.SendAsync(new ReplaceOwnerInvitationCommand(id, "x@customer.example"))).Error.Code);
        Assert.Equal(before, h.Repository.OwnerInvitations[id]);
    }
}
