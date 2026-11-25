using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.BuildingBlocks.Application.Commands;

/// <summary>A state-changing request. Runs through the pipeline: organization context, validation, authorization, idempotency, unit of work, audit.</summary>
public interface ICommand<TResponse>;

public interface ICommandHandler<in TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    Task<Result<TResponse>> HandleAsync(TCommand command, CancellationToken cancellationToken);
}

public interface ICommandBus
{
    Task<Result<TResponse>> SendAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default);
}

/// <summary>The command needs an organization. Without an organization context it throws before any query (Constitution I).</summary>
public interface IOrganizationScopedCommand;

/// <summary>The command needs a control-plane permission (deny by default, Constitution II).</summary>
public interface IPermissionGuarded
{
    string Permission { get; }
}

/// <summary>The command needs a recent strong authentication (step-up). Checked right after authorization; denied by default until module 010 registers the real verifier.</summary>
public interface IRequiresStepUp;

/// <summary>
/// Serialises every change that can leave an organization or the platform without an owner who can sign in (suspending a user, removing the owner role, disabling a platform
/// administrator). Held until the current unit of work ends, so a check made after it sees every earlier change.
/// </summary>
public interface IOwnershipLock
{
    Task AcquireAsync(CancellationToken cancellationToken);
}

public interface IStepUpVerifier
{
    Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken);
}

/// <summary>Default verifier until module 010 registers the real one: step-up is never satisfied (fail closed).</summary>
public sealed class DenyAllStepUpVerifier : IStepUpVerifier
{
    public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>
/// A command only the platform itself may issue (scheduled jobs, saga steps reported by other modules). It has no permission in the catalogue: the pipeline requires the current
/// actor to be of type <see cref="SystemActorType"/>, so a user token can never run it. Never map such a command to an HTTP endpoint.
/// </summary>
public interface ISystemCommand
{
    public const string SystemActorType = "system";
}

/// <summary>
/// Is the caller acting on the platform organization (platform owner/admin), as opposed to inside a tenant organization? Needed where the permission alone is shared between both
/// (for example <c>organization.read</c>). Denied by default until module 002 (platform bootstrap) registers the real check.
/// </summary>
public interface IPlatformCaller
{
    Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken);
}

public sealed class DenyAllPlatformCaller : IPlatformCaller
{
    public Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>A privileged command: its audit event is written in the same transaction as the change (Constitution V).</summary>
public interface IAuditedCommand
{
    string AuditAction { get; }
}

/// <summary>A creating command that accepts an <c>Idempotency-Key</c>.</summary>
public interface IIdempotentCommand
{
    string? IdempotencyKey { get; }
}

public interface IValidator<in TCommand>
{
    IEnumerable<ErrorDetail> Validate(TCommand command);
}

public interface IPermissionAuthorizer
{
    Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken);
}

/// <summary>Default authorizer until module 013 registers the real one: everything is denied (fail closed).</summary>
public sealed class DenyAllPermissionAuthorizer : IPermissionAuthorizer
{
    public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(false);
}

public interface IUnitOfWork
{
    Task BeginAsync(CancellationToken cancellationToken);

    Task CommitAsync(CancellationToken cancellationToken);

    Task RollbackAsync(CancellationToken cancellationToken);
}

/// <summary>Writes into the audit store inside the current unit of work.</summary>
public interface IAuditWriter
{
    Task WriteAsync(AuditRecord record, CancellationToken cancellationToken);
}

public sealed record AuditRecord(string Action, OrganizationId? OrganizationId, EventActor Actor, string CorrelationId, DateTimeOffset OccurredAt);

public interface ICurrentActor
{
    EventActor Actor { get; }
}

public interface IOrganizationContextAccessor
{
    IOrganizationContext? Current { get; }
}

public sealed class OrganizationContextMissingException : InvalidOperationException
{
    public OrganizationContextMissingException()
        : base("An organization-scoped command was dispatched without an organization context.")
    {
    }

    public OrganizationContextMissingException(string message)
        : base(message)
    {
    }

    public OrganizationContextMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed record IdempotencyRecord(string RequestHash, object Response);

public interface IIdempotencyStore
{
    Task<IdempotencyRecord?> FindAsync(string key, CancellationToken cancellationToken);

    Task SaveAsync(string key, IdempotencyRecord record, CancellationToken cancellationToken);
}

/// <summary>Single-instance store for tests and development. Production registers the PostgreSQL-backed store (module 016).</summary>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IdempotencyRecord> _records = new();

    public Task<IdempotencyRecord?> FindAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(_records.TryGetValue(key, out var record) ? record : null);

    public Task SaveAsync(string key, IdempotencyRecord record, CancellationToken cancellationToken)
    {
        _records[key] = record;
        return Task.CompletedTask;
    }
}

/// <summary>
/// A module's contribution to the organization statistics read model (FR-RLM-007): named counters for one organization (for example <c>users.total</c>, <c>applications.total</c>).
/// The caller passes the organization of the current context; implementations read through the normal organization-scoped (RLS) path and return counts only, never personal data.
/// </summary>
public interface IOrganizationStatisticsContributor
{
    Task<IReadOnlyDictionary<string, long>> GetCountersAsync(OrganizationId organizationId, CancellationToken cancellationToken);
}

/// <summary>
/// A module's section of the organization configuration document (FR-RLM-006): <c>applications</c>, <c>scopes</c>, <c>roles</c> or <c>identityProviders</c>. Sections must not contain
/// secrets or users; the exporter refuses a document that does.
/// </summary>
public interface IConfigSectionExporter
{
    string Section { get; }

    Task<System.Text.Json.Nodes.JsonArray> ExportAsync(OrganizationId organizationId, CancellationToken cancellationToken);
}
