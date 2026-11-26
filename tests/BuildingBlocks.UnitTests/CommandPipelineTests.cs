using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.BuildingBlocks.UnitTests;

public class CommandPipelineTests
{
    // ---- test doubles -------------------------------------------------------------------------------------------
    private sealed class Recorder
    {
        public List<string> Events { get; } = [];

        public int Begins => Events.Count(e => e == "begin");

        public int Commits => Events.Count(e => e == "commit");

        public int Rollbacks => Events.Count(e => e == "rollback");

        public int HandlerRuns => Events.Count(e => e == "handler");

        public List<AuditRecord> PersistedAudit { get; } = [];

        public List<AuditRecord> PendingAudit { get; } = [];
    }

    private sealed class FakeUnitOfWork(Recorder r) : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken cancellationToken)
        {
            r.Events.Add("begin");
            return Task.CompletedTask;
        }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            r.Events.Add("commit");
            r.PersistedAudit.AddRange(r.PendingAudit);
            r.PendingAudit.Clear();
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken cancellationToken)
        {
            r.Events.Add("rollback");
            r.PendingAudit.Clear();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAuditWriter(Recorder r, bool fail = false) : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken cancellationToken)
        {
            if (fail)
            {
                throw new InvalidOperationException("audit store down");
            }

            r.PendingAudit.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class AllowAll : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class FakeOrganization(OrganizationId id) : IOrganizationContext
    {
        public OrganizationId OrganizationId => id;

        public string Slug => "acme";

        public Uri Issuer => new("https://acme.auth.localhost/");
    }

    private sealed class FakeAccessor(IOrganizationContext? current) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => current;
    }

    private sealed class FixedCorrelation : ICorrelationContext
    {
        public string Id => "corr-12345678";
    }

    private sealed class FixedActor : ICurrentActor
    {
        public EventActor Actor => new("user", Guid.Parse("018f0000-0000-7000-8000-000000000001"));
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);
    }

    // commands
    private sealed record CreateThing(string Name) : ICommand<Guid>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<Guid>
    {
        public string Permission => "thing.create";

        public string AuditAction => "thing.created";

        public AuditDetails Audit(Guid response, OrganizationId? organization) => AuditDetails.On("thing", response, [Name]);
    }

    private sealed record Idem(string Name, string? IdempotencyKey) : ICommand<string>, IIdempotentCommand;

    private sealed class CreateThingHandler(Recorder r, Func<Result<Guid>>? behaviour = null) : ICommandHandler<CreateThing, Guid>
    {
        public Task<Result<Guid>> HandleAsync(CreateThing command, CancellationToken cancellationToken)
        {
            r.Events.Add("handler");
            return Task.FromResult(behaviour?.Invoke() ?? Result.Success(Guid.CreateVersion7()));
        }
    }

    private sealed class IdemHandler(Recorder r) : ICommandHandler<Idem, string>
    {
        public Task<Result<string>> HandleAsync(Idem command, CancellationToken cancellationToken)
        {
            r.Events.Add("handler");
            return Task.FromResult(Result.Success("created-" + command.Name));
        }
    }

    private sealed class NameValidator(Recorder r) : IValidator<CreateThing>
    {
        public IEnumerable<ErrorDetail> Validate(CreateThing command)
        {
            r.Events.Add("validate");
            if (string.IsNullOrWhiteSpace(command.Name))
            {
                yield return new ErrorDetail("name", "required", "Name is required.");
            }
        }
    }

    private static (ICommandBus Bus, Recorder Rec) Build(
        bool allow = true,
        bool withOrganization = true,
        Func<Result<Guid>>? handlerBehaviour = null,
        bool auditFails = false)
    {
        var rec = new Recorder();
        var services = new ServiceCollection();
        services.AddSingleton(rec);
        services.AddSynvroCommands();
        services.AddSingleton<IUnitOfWork>(new FakeUnitOfWork(rec));
        services.AddSingleton<IAuditWriter>(new FakeAuditWriter(rec, auditFails));
        services.AddSingleton<IOrganizationContextAccessor>(new FakeAccessor(withOrganization ? new FakeOrganization(OrganizationId.New()) : null));
        services.AddSingleton<ICorrelationContext, FixedCorrelation>();
        services.AddSingleton<ICurrentActor, FixedActor>();
        services.AddSingleton<IClock, FixedClock>();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        if (allow)
        {
            services.AddSingleton<IPermissionAuthorizer, AllowAll>();
        }

        services.AddSingleton<IValidator<CreateThing>>(new NameValidator(rec));
        services.AddSingleton<ICommandHandler<CreateThing, Guid>>(new CreateThingHandler(rec, handlerBehaviour));
        services.AddSingleton<ICommandHandler<Idem, string>>(new IdemHandler(rec));
        return (services.BuildServiceProvider().GetRequiredService<ICommandBus>(), rec);
    }

    // ---- AS-FND-07 ----------------------------------------------------------------------------------------------
    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task A_command_that_fails_validation_opens_no_transaction_and_writes_no_audit_event()
    {
        var (bus, rec) = Build();

        var result = await bus.SendAsync(new CreateThing(" "));

        Assert.True(result.IsFailure);
        Assert.Equal("validation.failed", result.Error.Code);
        Assert.Contains(result.Error.Details, d => d.Field == "name");
        Assert.Equal(0, rec.Begins);
        Assert.Equal(0, rec.HandlerRuns);
        Assert.Empty(rec.PersistedAudit);
        Assert.Empty(rec.PendingAudit);
    }

    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task A_command_that_throws_after_validation_rolls_back_including_the_audit_row()
    {
        var (bus, rec) = Build(handlerBehaviour: () => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => bus.SendAsync(new CreateThing("ok")));

        Assert.Equal(1, rec.Begins);
        Assert.Equal(1, rec.Rollbacks);
        Assert.Equal(0, rec.Commits);
        Assert.Empty(rec.PersistedAudit);
    }

    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task A_successful_command_commits_once_and_persists_its_audit_event_in_the_same_transaction()
    {
        var (bus, rec) = Build();

        var result = await bus.SendAsync(new CreateThing("ok"));

        Assert.True(result.IsSuccess);
        Assert.Equal(["validate", "begin", "handler", "commit"], rec.Events);
        var audit = Assert.Single(rec.PersistedAudit);
        Assert.Equal("thing.created", audit.Action);
        Assert.Equal("corr-12345678", audit.CorrelationId);
        Assert.NotNull(audit.OrganizationId);
        Assert.Equal("user", audit.Actor.Type);
    }

    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task A_handler_failure_result_rolls_back_and_writes_no_audit_event()
    {
        var (bus, rec) = Build(handlerBehaviour: () => Result.Failure<Guid>(Error.Conflict("thing.exists", "Already there.")));

        var result = await bus.SendAsync(new CreateThing("ok"));

        Assert.Equal("thing.exists", result.Error.Code);
        Assert.Equal(1, rec.Rollbacks);
        Assert.Equal(0, rec.Commits);
        Assert.Empty(rec.PersistedAudit);
    }

    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task If_the_audit_event_cannot_be_written_the_command_does_not_commit()
    {
        var (bus, rec) = Build(auditFails: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => bus.SendAsync(new CreateThing("ok")));

        Assert.Equal(0, rec.Commits);
        Assert.Equal(1, rec.Rollbacks);
    }

    // ---- authorization: deny by default -------------------------------------------------------------------------
    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task Without_an_authorizer_every_permissioned_command_is_denied_and_nothing_runs()
    {
        var (bus, rec) = Build(allow: false);

        var result = await bus.SendAsync(new CreateThing("ok"));

        Assert.Equal(ErrorKind.Forbidden, result.Error.Kind);
        Assert.Equal("authz.denied", result.Error.Code);
        Assert.Equal(0, rec.Begins);
        Assert.Equal(0, rec.HandlerRuns);
    }

    // ---- organization context: fail closed -----------------------------------------------------------------------------
    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task A_organization_scoped_command_without_a_organization_context_throws_before_anything_else_runs()
    {
        var (bus, rec) = Build(withOrganization: false);

        await Assert.ThrowsAsync<OrganizationContextMissingException>(() => bus.SendAsync(new CreateThing("ok")));

        Assert.Empty(rec.Events);
    }

    // ---- idempotency --------------------------------------------------------------------------------------------
    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task The_same_idempotency_key_and_body_replays_the_original_response_without_running_the_handler_again()
    {
        var (bus, rec) = Build();

        var first = await bus.SendAsync(new Idem("a", "key-1"));
        var second = await bus.SendAsync(new Idem("a", "key-1"));

        Assert.Equal(first.Value, second.Value);
        Assert.Equal(1, rec.HandlerRuns);
    }

    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task The_same_idempotency_key_with_a_different_body_is_rejected()
    {
        var (bus, rec) = Build();

        await bus.SendAsync(new Idem("a", "key-1"));
        var second = await bus.SendAsync(new Idem("different", "key-1"));

        Assert.Equal("idempotency.key_reuse", second.Error.Code);
        Assert.Equal(1, rec.HandlerRuns);
    }

    [Fact]
    [Trait("FR", "FR-FND-006")]
    [Trait("AS", "AS-FND-07")]
    public async Task Commands_without_an_idempotency_key_always_run()
    {
        var (bus, rec) = Build();

        await bus.SendAsync(new Idem("a", null));
        await bus.SendAsync(new Idem("a", null));

        Assert.Equal(2, rec.HandlerRuns);
    }
}
