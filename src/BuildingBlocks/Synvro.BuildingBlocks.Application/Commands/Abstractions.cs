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

/// <summary>Step-up that depends on what the request changes: asked for only when <see cref="RequiresStepUp"/> says so.</summary>
public interface IRequiresStepUpWhen
{
    bool RequiresStepUp { get; }
}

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
/// For a change that gives or takes roles without naming them in the command, such as putting a person into a group that has roles (FR-ORG-004, AB-14). Implemented by module 013, which
/// asks what assigning those roles directly would ask: <c>role.assign</c>, step-up, and for every role gained that it exists, may be given to a group and is within the caller's own
/// permissions. Nothing to gain and nothing to lose is always allowed. Call it inside the command's unit of work: the roles gained are held until it ends.
/// </summary>
public interface IRoleGrantGate
{
    Task<Synvro.BuildingBlocks.Domain.Result> CheckAsync(IReadOnlyCollection<string> gained, IReadOnlyCollection<string> lost, CancellationToken cancellationToken);

    /// <summary>What giving someone the administration of a unit asks: step-up, and holding in that unit everything a unit administrator holds. Refused unless module 013 is there.</summary>
    Task<Synvro.BuildingBlocks.Domain.Result> CheckUnitAdminAsync(Guid unitId, CancellationToken cancellationToken) =>
        Task.FromResult(Synvro.BuildingBlocks.Domain.Result.Failure(Synvro.BuildingBlocks.Domain.Error.Forbidden("authz.denied", "You are not allowed to perform this action.")));
}

/// <summary>Without module 013 no change of roles is allowed (fail closed).</summary>
public sealed class DenyRoleGrantGate : IRoleGrantGate
{
    public Task<Synvro.BuildingBlocks.Domain.Result> CheckAsync(IReadOnlyCollection<string> gained, IReadOnlyCollection<string> lost, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gained);
        ArgumentNullException.ThrowIfNull(lost);
        return Task.FromResult(gained.Count == 0 && lost.Count == 0
            ? Synvro.BuildingBlocks.Domain.Result.Success()
            : Synvro.BuildingBlocks.Domain.Result.Failure(Synvro.BuildingBlocks.Domain.Error.Forbidden("authz.denied", "You are not allowed to perform this action.")));
    }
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

/// <summary>A privileged command: its audit event is written in the same transaction as the change (Constitution V). Declare <see cref="IAuditedCommand{TResponse}"/>.</summary>
public interface IAuditedCommand
{
    string AuditAction { get; }

    /// <summary>What the command acted on, given its successful response (FR-AUD-001).</summary>
    AuditDetails DescribeAudit(object response, OrganizationId? organization);

    /// <summary>
    /// What a refused attempt was aimed at (AS-AUD-10). There is no response, and the caller may be allowed nothing: name only an id the request already carries in a checked form
    /// (never text a person typed), or nothing. There is no default.
    /// </summary>
    AuditDetails Attempted(OrganizationId? organization);
}

/// <summary>The form commands declare. There is no default target: a command that names none does not compile.</summary>
public interface IAuditedCommand<TResponse> : IAuditedCommand
{
    /// <param name="response">The successful response, which carries the id of anything the command created.</param>
    /// <param name="organization">The organization the request runs in, if any.</param>
    AuditDetails Audit(TResponse response, OrganizationId? organization);

    AuditDetails IAuditedCommand.DescribeAudit(object response, OrganizationId? organization) => Audit((TResponse)response, organization);
}

/// <summary>
/// A command whose records go into a second trail besides the one of the request (FR-RLM-009: the platform's and the organization's). Its module registers an
/// <see cref="ISecondAuditTrail{TCommand}"/>; the pipeline fails without one.
/// </summary>
public interface IAuditedInTwoTrails : IAuditedCommand;

/// <summary>
/// Finds the second trail of a command, for the record of a success (inside the command's transaction) and of a refusal (after it). It is also asked about refused callers, who may be
/// allowed nothing: it must return null unless the caller is a party that may write into that trail, or anyone could fill another organization's trail.
/// </summary>
public interface ISecondAuditTrail<in TCommand>
{
    Task<OrganizationId?> FindAsync(TCommand command, CancellationToken cancellationToken);
}

/// <summary>What an audit record is about. A type name and an id that is public inside its organization: never a name, an address or a secret (FR-AUD-006).</summary>
public sealed record AuditTarget(string Type, string Id);

/// <summary><paramref name="Roles"/> are role references, for a change of someone's access (the target is that user or client).</summary>
public sealed record AuditDetails(AuditTarget? Target, IReadOnlyList<string>? Roles = null, IReadOnlyList<string>? Claims = null)
{
    /// <summary>For the few commands that have no single object to name.</summary>
    public static AuditDetails NoTarget { get; } = new((AuditTarget?)null);

    public static AuditDetails On(string type, string id, IReadOnlyList<string>? roles = null) => new(new AuditTarget(type, id), roles);

    public static AuditDetails On(string type, Guid id, IReadOnlyList<string>? roles = null) => On(type, id.ToString(), roles);

    public static AuditDetails OnOrganization(OrganizationId? organization) => organization is { } id ? On("organization", id.Value) : NoTarget;

    /// <summary>A role reference is a built-in name or a custom role's id; an id is written one way, whatever the caller sent.</summary>
    public static AuditDetails OnRole(string roleRef) => On("role", Guid.TryParse(roleRef, out var id) ? id.ToString() : roleRef);
}

/// <summary>A creating command that accepts an <c>Idempotency-Key</c>.</summary>
public interface IIdempotentCommand
{
    string? IdempotencyKey { get; }
}

/// <summary>
/// An idempotent command whose response carries a secret that is shown once (FR-AUD-006). What is kept to replay the command is <see cref="ForReplay"/> of the response: without the secret.
/// </summary>
public interface IReplaysWithoutSecrets<TResponse>
{
    TResponse ForReplay(TResponse response);
}

public interface IValidator<in TCommand>
{
    IEnumerable<ErrorDetail> Validate(TCommand command);
}

public interface IPermissionAuthorizer
{
    /// <summary>Whether the actor holds the permission for the whole organization. A refusal is recorded.</summary>
    Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken);

    /// <summary>Whether the actor holds it for the whole organization, or for this resource (a unit administrator in their own unit). A refusal is recorded.</summary>
    Task<bool> IsAllowedAsync(string permission, ResourceScope scope, CancellationToken cancellationToken) => IsAllowedAsync(permission, cancellationToken);

    /// <summary>As <see cref="IsAllowedAsync(string, CancellationToken)"/> without recording a refusal: for a rule that only narrows what a permitted actor may do.</summary>
    Task<bool> HoldsAsync(string permission, CancellationToken cancellationToken) => IsAllowedAsync(permission, cancellationToken);

    /// <summary>The units in which the actor holds the permission without holding it for the whole organization.</summary>
    Task<IReadOnlyList<Guid>> UnitsWhereAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([]);
}

/// <summary>What a command acts on, for permissions that can be held for one unit only. A group stands for the unit it is in.</summary>
public sealed record ResourceScope(string Kind, Guid Id)
{
    public const string UnitKind = "unit";

    public const string GroupKind = "group";

    public static ResourceScope Unit(Guid id) => new(UnitKind, id);

    public static ResourceScope Group(Guid id) => new(GroupKind, id);
}

/// <summary>A guarded command that a permission held for its resource is enough for.</summary>
public interface IResourceScoped : IPermissionGuarded
{
    ResourceScope Scope { get; }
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

/// <param name="Refusal">Set when the record is of a refused attempt (outcome <c>denied</c>): the error code of the refusal, a constant of the code. Nothing changed.</param>
public sealed record AuditRecord(string Action, OrganizationId? OrganizationId, EventActor Actor, string CorrelationId, DateTimeOffset OccurredAt, AuditTarget? Target = null, IReadOnlyList<string>? Roles = null, string? Refusal = null, bool SecondTrail = false, IReadOnlyList<string>? Claims = null);

/// <summary>
/// Records an attempted change that was refused for access (AS-AUD-10), outside any unit of work of the command. It limits how many it stores for one caller, and it never throws:
/// the refusal stands whether or not it could be recorded.
/// </summary>
public interface IRefusalAuditor
{
    Task RecordAsync(AuditRecord record);
}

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

/// <summary>The limits of an <c>Idempotency-Key</c> (FR-API-003).</summary>
public static class IdempotencyLimits
{
    /// <summary>How long a key stands for the request it was first used with.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    public const int MaxKeyLength = 128;
}

public interface IIdempotencyStore
{
    /// <summary>
    /// Called inside the command's unit of work, before the handler. Holds the key until that unit of work ends, so that a second request with it waits and then finds what the first
    /// one kept, and returns the record still within <see cref="IdempotencyLimits.Window"/>, if there is one.
    /// </summary>
    Task<IdempotencyRecord?> ClaimAsync(string key, CancellationToken cancellationToken);

    Task SaveAsync(string key, IdempotencyRecord record, CancellationToken cancellationToken);
}

/// <summary>Single-instance store for tests and development. Production registers the PostgreSQL-backed store (module 016).</summary>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IdempotencyRecord> _records = new();

    public Task<IdempotencyRecord?> ClaimAsync(string key, CancellationToken cancellationToken) =>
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

/// <summary>
/// One table an erasure step empties of an organization's rows (FR-RLM-010). A batch is chosen by the columns of <paramref name="Key"/>, and all rows of the chosen values go together.
/// Besides these, <c>organization_id</c> and what <paramref name="Only"/> asks, the erasing role may read no column. <paramref name="Only"/> is a fixed SQL condition on the table, named
/// <c>t</c>, for the rows that may go now; it must hold for every row that shares a key. While other rows remain, the step is not complete. All of it is code, never input.
/// </summary>
public sealed record ErasureTable(string Name, IReadOnlyList<string> Key, string? Only = null);

/// <summary>A module's data step of the erasure of an organization (FR-RLM-010): the tables it empties, children before parents.</summary>
public interface IOrganizationErasureStep
{
    /// <summary>Stored with the completed step; lower case letters, digits and hyphens.</summary>
    string Name { get; }

    IReadOnlyList<ErasureTable> Tables { get; }
}

public sealed record OrganizationErasureStep(string Name, IReadOnlyList<ErasureTable> Tables) : IOrganizationErasureStep;

/// <summary>
/// One module's part in a person's export and deletion (FR-USR-009). Both kinds of SQL name the person as <c>@u</c> and run with <c>app.organization_id</c> set, so that row-level security keeps
/// them to one organization. <paramref name="ExportSql"/> returns one JSON value as text and never a password hash, secret, token or code; <paramref name="RemoveSql"/> runs in order, in the
/// transaction that marks the person deleted.
/// </summary>
public sealed record PersonalDataStep(string Name, string? ExportSql, IReadOnlyList<string> RemoveSql);

/// <summary>
/// Runs once a command's transaction has committed, without the caller's cancellation: for what has to be done in other modules after they can see the change, and done again after it was
/// done before. A failure reaches the caller although the command committed, so sending the command again must be safe.
/// </summary>
public interface IAfterCommit<in TCommand>
{
    Task RunAsync(TCommand command, CancellationToken cancellationToken);
}
