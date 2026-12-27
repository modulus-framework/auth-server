using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Application.Policies;

public sealed record PolicyDto(Guid Id, string Key, string? Description, int? ActiveVersion, [property: System.Text.Json.Serialization.JsonIgnore] int RowVersion = 0);

public sealed record PolicyPage(IReadOnlyList<PolicyDto> Items, string? NextCursor);

public sealed record PolicyVersionDto(int Version, string State, JsonElement Definition, string Hash, DateTimeOffset CreatedAt);

public sealed record FixtureResultDto(string Name, string Expected, string Actual, string Reason, bool Passed);

public sealed record TestResultDto(bool Passed, IReadOnlyList<FixtureResultDto> Results);

/// <summary>The state names of a policy version (state-machines.md).</summary>
public static class PolicyStates
{
    public const string Draft = "Draft";
    public const string Tested = "Tested";
    public const string Published = "Published";
    public const string Superseded = "Superseded";
}

/// <summary>Policies of the current organization (RLS), inside the running unit of work.</summary>
/// <summary>A published version: the policy key, its version number and its definition as stored.</summary>
public sealed record PublishedPolicy(string Key, int Version, string Definition);

public interface IPolicyStore
{
    /// <summary>False when the key is taken.</summary>
    Task<bool> AddAsync(Guid organization, Guid id, string key, string? description, CancellationToken cancellationToken);

    /// <summary>With <paramref name="forUpdate"/> the policy stays locked until the transaction ends, so that version numbers and publishing cannot overtake each other.</summary>
    Task<PolicyDto?> FindAsync(Guid id, bool forUpdate, CancellationToken cancellationToken);

    /// <summary>By key, after <paramref name="after"/>.</summary>
    Task<IReadOnlyList<PolicyDto>> ListAsync(string? after, int limit, CancellationToken cancellationToken);

    Task<bool> UpdateAsync(Guid id, string? description, int expectedVersion, CancellationToken cancellationToken);

    /// <summary>With every version.</summary>
    Task DeleteAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Stores the next version of the policy and returns its number.</summary>
    Task<int> AddVersionAsync(Guid organization, Guid policy, string state, string definition, string hash, Guid createdBy, DateTimeOffset at, CancellationToken cancellationToken);

    Task<PolicyVersionDto?> VersionAsync(Guid policy, int version, CancellationToken cancellationToken);

    /// <summary>The published version of every policy, for the evaluate API (FR-AZ-004).</summary>
    Task<IReadOnlyList<PublishedPolicy>> PublishedAsync(CancellationToken cancellationToken);

    Task SetStateAsync(Guid policy, int version, string state, CancellationToken cancellationToken);

    /// <summary>Supersedes the published version, if any, and publishes this one.</summary>
    Task PublishAsync(Guid policy, int version, CancellationToken cancellationToken);
}

public abstract record PolicyCommand(Guid PolicyId)
{
    protected AuditDetails Target() => AuditDetails.On("policy", PolicyId);
}

public sealed record CreatePolicyCommand(string? Key, string? Description, string? IdempotencyKey)
    : ICommand<PolicyDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<PolicyDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "policy.manage";

    string IAuditedCommand.AuditAction => "policy.create";

    AuditDetails IAuditedCommand<PolicyDto>.Audit(PolicyDto response, OrganizationId? organization) => AuditDetails.On("policy", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed record UpdatePolicyCommand(Guid PolicyId, string? Key, string? Description, int? IfMatch)
    : PolicyCommand(PolicyId), ICommand<PolicyDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<PolicyDto>
{
    string IPermissionGuarded.Permission => "policy.manage";

    string IAuditedCommand.AuditAction => "policy.update";

    AuditDetails IAuditedCommand<PolicyDto>.Audit(PolicyDto response, OrganizationId? organization) => Target();

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => Target();
}

/// <summary>Removing a policy removes an active control, so it asks for step-up as publishing does.</summary>
public sealed record DeletePolicyCommand(Guid PolicyId)
    : PolicyCommand(PolicyId), ICommand<PolicyDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<PolicyDto>
{
    string IPermissionGuarded.Permission => "policy.manage";

    string IAuditedCommand.AuditAction => "policy.delete";

    AuditDetails IAuditedCommand<PolicyDto>.Audit(PolicyDto response, OrganizationId? organization) => Target();

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => Target();
}

public sealed record CreatePolicyVersionCommand(Guid PolicyId, string? Definition, string? IdempotencyKey)
    : PolicyCommand(PolicyId), ICommand<PolicyVersionDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<PolicyVersionDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "policy.manage";

    string IAuditedCommand.AuditAction => "policy.version.create";

    AuditDetails IAuditedCommand<PolicyVersionDto>.Audit(PolicyVersionDto response, OrganizationId? organization) => Target();

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => Target();
}

public sealed record TestPolicyVersionCommand(Guid PolicyId, int Version, IReadOnlyList<JsonElement>? Fixtures)
    : PolicyCommand(PolicyId), ICommand<TestResultDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<TestResultDto>
{
    public const int MaxFixtures = 100;

    string IPermissionGuarded.Permission => "policy.manage";

    string IAuditedCommand.AuditAction => "policy.version.test";

    AuditDetails IAuditedCommand<TestResultDto>.Audit(TestResultDto response, OrganizationId? organization) => Target();

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => Target();
}

public sealed record PublishPolicyVersionCommand(Guid PolicyId, int Version)
    : PolicyCommand(PolicyId), ICommand<PolicyVersionDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<PolicyVersionDto>
{
    string IPermissionGuarded.Permission => "policy.publish";

    string IAuditedCommand.AuditAction => "policy.publish";

    AuditDetails IAuditedCommand<PolicyVersionDto>.Audit(PolicyVersionDto response, OrganizationId? organization) => Target();

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => Target();
}

public sealed record RollbackPolicyVersionCommand(Guid PolicyId, int Version)
    : PolicyCommand(PolicyId), ICommand<PolicyVersionDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<PolicyVersionDto>
{
    string IPermissionGuarded.Permission => "policy.publish";

    string IAuditedCommand.AuditAction => "policy.rollback";

    AuditDetails IAuditedCommand<PolicyVersionDto>.Audit(PolicyVersionDto response, OrganizationId? organization) => Target();

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => Target();
}

internal static partial class PolicyRules
{
    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,99}$")]
    public static partial Regex Key();

    public static bool Description(string? value) => value is null || (value.Length <= 500 && !value.Any(char.IsControl));

    public static Result<T> NotFound<T>() => Result.Failure<T>(Error.NotFound("policy.not_found", "No such policy."));

    public static Result<T> NoVersion<T>() => Result.Failure<T>(Error.NotFound("policy.version_not_found", "The policy has no such version."));

    public static Result<T> Invalid<T>(string code, string message) => Result.Failure<T>(Error.Validation(code, message));

    public static Guid Organization(IOrganizationContextAccessor context) => (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
}

/// <summary>The commands of the policy lifecycle: draft, test, publish, roll back (FR-AZ-003, plan section 5).</summary>
public sealed class PolicyHandlers(
    IPolicyStore store, IOrganizationContextAccessor context, ICurrentActor actor, IEventOutbox outbox, ICorrelationContext correlation, IClock clock, TimeProvider time)
    : ICommandHandler<CreatePolicyCommand, PolicyDto>, ICommandHandler<UpdatePolicyCommand, PolicyDto>, ICommandHandler<DeletePolicyCommand, PolicyDto>,
        ICommandHandler<CreatePolicyVersionCommand, PolicyVersionDto>, ICommandHandler<TestPolicyVersionCommand, TestResultDto>,
        ICommandHandler<PublishPolicyVersionCommand, PolicyVersionDto>, ICommandHandler<RollbackPolicyVersionCommand, PolicyVersionDto>
{
    public async Task<Result<PolicyDto>> HandleAsync(CreatePolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Key is not { } key || !PolicyRules.Key().IsMatch(key))
        {
            return PolicyRules.Invalid<PolicyDto>("policy.key_invalid", "A key is 1 to 100 of a-z, 0-9, '.', '_' and '-', starting with a letter or digit.");
        }

        if (!PolicyRules.Description(command.Description))
        {
            return PolicyRules.Invalid<PolicyDto>("policy.description_invalid", "A description is at most 500 characters.");
        }

        var id = Guid.CreateVersion7();
        return await store.AddAsync(PolicyRules.Organization(context), id, key, command.Description, cancellationToken)
            ? Result.Success(new PolicyDto(id, key, command.Description, null, 1))
            : Result.Failure<PolicyDto>(Error.Conflict("policy.key_taken", "A policy with this key already exists."));
    }

    public async Task<Result<PolicyDto>> HandleAsync(UpdatePolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.PolicyId, forUpdate: true, cancellationToken) is not { } policy)
        {
            return PolicyRules.NotFound<PolicyDto>();
        }

        if (command.IfMatch is not { } expected)
        {
            return PolicyRules.Invalid<PolicyDto>("policy.if_match_required", "Read the policy and send its ETag as If-Match.");
        }

        if (command.Key is not null && command.Key != policy.Key)
        {
            return PolicyRules.Invalid<PolicyDto>("policy.key_immutable", "The key of a policy does not change; its versions name it.");
        }

        if (!PolicyRules.Description(command.Description))
        {
            return PolicyRules.Invalid<PolicyDto>("policy.description_invalid", "A description is at most 500 characters.");
        }

        return await store.UpdateAsync(policy.Id, command.Description, expected, cancellationToken)
            ? Result.Success(policy with { Description = command.Description, RowVersion = expected + 1 })
            : Result.Failure<PolicyDto>(Error.Conflict("policy.stale_version", "The policy changed since it was read."));
    }

    public async Task<Result<PolicyDto>> HandleAsync(DeletePolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.PolicyId, forUpdate: true, cancellationToken) is not { } policy)
        {
            return PolicyRules.NotFound<PolicyDto>();
        }

        await store.DeleteAsync(policy.Id, cancellationToken);
        return Result.Success(policy);
    }

    public async Task<Result<PolicyVersionDto>> HandleAsync(CreatePolicyVersionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await store.FindAsync(command.PolicyId, forUpdate: true, cancellationToken) is not { } policy)
        {
            return PolicyRules.NotFound<PolicyVersionDto>();
        }

        var organization = PolicyRules.Organization(context);
        var parsed = PolicyDefinition.Parse(command.Definition ?? "null", organization);
        if (parsed.IsFailure)
        {
            return Result.Failure<PolicyVersionDto>(parsed.Error);
        }

        // Verdicts name policies by the definition's id, so it has to be the policy's own key.
        if (parsed.Value.Id != policy.Key)
        {
            return PolicyRules.Invalid<PolicyVersionDto>("policy.invalid", "The 'id' of a definition is the policy's key.");
        }

        using var document = JsonDocument.Parse(command.Definition!);
        var compact = JsonSerializer.Serialize(document.RootElement);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(compact)));
        var version = await store.AddVersionAsync(organization, policy.Id, PolicyStates.Draft, compact, hash, actor.Actor.Id ?? Guid.Empty, clock.UtcNow, cancellationToken);
        return Result.Success((await store.VersionAsync(policy.Id, version, cancellationToken))!);
    }

    public async Task<Result<TestResultDto>> HandleAsync(TestPolicyVersionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (policy, version, failure) = await LoadAsync<TestResultDto>(command.PolicyId, command.Version, cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        if (command.Fixtures is not { Count: > 0 and <= TestPolicyVersionCommand.MaxFixtures } fixtures)
        {
            return PolicyRules.Invalid<TestResultDto>("policy.fixtures_invalid", $"Give 1 to {TestPolicyVersionCommand.MaxFixtures} fixtures.");
        }

        var organization = PolicyRules.Organization(context);
        var parsed = PolicyDefinition.Parse(version!.Definition.GetRawText(), organization);
        if (parsed.IsFailure)
        {
            return Result.Failure<TestResultDto>(parsed.Error);
        }

        var results = new List<FixtureResultDto>();
        foreach (var fixture in fixtures)
        {
            if (PolicyFixture.Read(fixture, organization) is not { } read)
            {
                return PolicyRules.Invalid<TestResultDto>("policy.fixtures_invalid", "A fixture has 'action', 'resource' with 'type', and 'expect' of allow, deny or notApplicable.");
            }

            var verdict = PolicyEngine.Evaluate([parsed.Value], read.Request, time);
            var actual = JsonNamingPolicy.CamelCase.ConvertName(verdict.Decision.ToString());
            results.Add(new(read.Name ?? $"fixture {results.Count + 1}", read.Expected, actual, verdict.Reason, actual == read.Expected));
        }

        var passed = results.All(r => r.Passed);
        if (version.State is PolicyStates.Draft or PolicyStates.Tested)
        {
            await store.SetStateAsync(policy!.Id, version.Version, passed ? PolicyStates.Tested : PolicyStates.Draft, cancellationToken);
        }

        return Result.Success(new TestResultDto(passed, results));
    }

    public async Task<Result<PolicyVersionDto>> HandleAsync(PublishPolicyVersionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (policy, version, failure) = await LoadAsync<PolicyVersionDto>(command.PolicyId, command.Version, cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        if (version!.State != PolicyStates.Tested)
        {
            return Result.Failure<PolicyVersionDto>(Error.Conflict("policy.not_tested", "Only a version whose fixtures passed is published."));
        }

        await store.PublishAsync(policy!.Id, version.Version, cancellationToken);
        await PublishedAsync("policy.published", policy.Id, version.Version, cancellationToken);
        return Result.Success(version with { State = PolicyStates.Published });
    }

    /// <summary>History does not change: the content of an earlier published version becomes a new published version.</summary>
    public async Task<Result<PolicyVersionDto>> HandleAsync(RollbackPolicyVersionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (policy, version, failure) = await LoadAsync<PolicyVersionDto>(command.PolicyId, command.Version, cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        if (version!.State != PolicyStates.Superseded)
        {
            return Result.Failure<PolicyVersionDto>(Error.Conflict("policy.not_published", "Only a version that was published before can be rolled back to."));
        }

        var number = await store.AddVersionAsync(
            PolicyRules.Organization(context), policy!.Id, PolicyStates.Tested, version.Definition.GetRawText(), version.Hash, actor.Actor.Id ?? Guid.Empty, clock.UtcNow, cancellationToken);
        await store.PublishAsync(policy.Id, number, cancellationToken);
        await PublishedAsync("policy.rolled_back", policy.Id, number, cancellationToken);
        return Result.Success((await store.VersionAsync(policy.Id, number, cancellationToken))!);
    }

    private async Task<(PolicyDto? Policy, PolicyVersionDto? Version, Result<T>? Failure)> LoadAsync<T>(Guid policyId, int number, CancellationToken cancellationToken)
    {
        if (await store.FindAsync(policyId, forUpdate: true, cancellationToken) is not { } policy)
        {
            return (null, null, PolicyRules.NotFound<T>());
        }

        return await store.VersionAsync(policyId, number, cancellationToken) is { } version ? (policy, version, null) : (null, null, PolicyRules.NoVersion<T>());
    }

    private Task PublishedAsync(string type, Guid policy, int version, CancellationToken cancellationToken) =>
        outbox.EnqueueAsync(
            EventEnvelope.Create(type, new OrganizationId(PolicyRules.Organization(context)), correlation.Id, actor.Actor, new PolicyVersionPublished(policy, version), clock), cancellationToken);
}

/// <summary>A fixture has the shape of an <c>evaluate</c> request (<c>subject</c>, <c>action</c>, <c>resource</c>, <c>context</c>), a name and the expected decision.</summary>
internal sealed record PolicyFixture(string? Name, string Expected, PolicyRequest Request)
{
    public static PolicyFixture? Read(JsonElement fixture, Guid organization)
    {
        if (fixture.ValueKind != JsonValueKind.Object || PolicyRequestReader.Text(fixture, "expect") is not ("allow" or "deny" or "notApplicable") || PolicyRequestReader.Read(fixture, organization) is not { } request)
        {
            return null;
        }

        return new PolicyFixture(PolicyRequestReader.Text(fixture, "name"), PolicyRequestReader.Text(fixture, "expect")!, request);
    }
}

/// <summary>
/// Reads a request about one action on one resource: the body of an <c>evaluate</c> call and a policy fixture (FR-AZ-003). The attributes are flattened as the engine names them:
/// <c>subject.*</c> and <c>context.*</c> from the objects of those names, <c>resource.*</c> from <c>resource.attributes</c>.
/// </summary>
internal static class PolicyRequestReader
{
    /// <summary>The request, or null when <c>action</c> is missing or empty or <c>resource.type</c> is missing.</summary>
    public static PolicyRequest? Read(JsonElement body, Guid organization)
    {
        if (body.ValueKind != JsonValueKind.Object || Text(body, "action") is not { Length: > 0 } action
            || !body.TryGetProperty("resource", out var resource) || resource.ValueKind != JsonValueKind.Object || Text(resource, "type") is not { Length: > 0 } type)
        {
            return null;
        }

        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        void Add(JsonElement from, string prefix)
        {
            if (from.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in from.EnumerateObject())
                {
                    attributes[prefix + property.Name] = property.Value;
                }
            }
        }

        foreach (var space in (string[])["subject", "context"])
        {
            if (body.TryGetProperty(space, out var values))
            {
                Add(values, space + ".");
            }
        }

        if (resource.TryGetProperty("attributes", out var own))
        {
            Add(own, "resource.");
        }

        Add(resource, "resource.");
        attributes.Remove("resource.attributes");
        return new PolicyRequest(organization, action, type, attributes);
    }

    public static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>Reads (<c>policy.read</c>).</summary>
public sealed class PolicyQueries(IPolicyStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public async Task<Result<PolicyDto>> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await ReadAsync(async () => await store.FindAsync(id, forUpdate: false, cancellationToken) is { } policy ? Result.Success(policy) : PolicyRules.NotFound<PolicyDto>(), cancellationToken);

    /// <summary>By key; the cursor is the last key, base64.</summary>
    public async Task<Result<PolicyPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        string? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            var bytes = new byte[cursor.Length];
            if (!Convert.TryFromBase64String(cursor, bytes, out var written) || !PolicyRules.Key().IsMatch(after = Encoding.UTF8.GetString(bytes, 0, written)))
            {
                return PolicyRules.Invalid<PolicyPage>("request.invalid_cursor", "The cursor is not valid.");
            }
        }

        var size = Math.Clamp(limit ?? 50, 1, 100);
        return await ReadAsync(async () =>
        {
            var found = await store.ListAsync(after, size + 1, cancellationToken);
            var items = found.Take(size).ToList();
            return Result.Success(new PolicyPage(items, found.Count > size ? Convert.ToBase64String(Encoding.UTF8.GetBytes(items[^1].Key)) : null));
        }, cancellationToken);
    }

    private async Task<Result<T>> ReadAsync<T>(Func<Task<Result<T>>> read, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("policy.read", cancellationToken))
        {
            return Result.Failure<T>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await read();
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
