using System.Text;
using System.Text.Json;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Application.Policies;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Application.Decisions;

public sealed record EvaluationDto(Guid DecisionId, string Decision, IReadOnlyList<string> Reasons, IReadOnlyList<string> PolicyVersions);

public sealed record DecisionLogItemDto(Guid DecisionId, DateTimeOffset At, Guid Subject, string Action, string Decision, IReadOnlyList<string> PolicyVersions);

public sealed record DecisionPage(IReadOnlyList<DecisionLogItemDto> Items, string? NextCursor);

/// <summary>One decision as it is written to the log. It holds no request body and no token (FR-AZ-003, F5).</summary>
public sealed record DecisionRecord(Guid Id, Guid Organization, DateTimeOffset At, Guid Subject, string Action, string Decision, IReadOnlyList<string> Reasons, IReadOnlyList<string> PolicyVersions, string CallerType, Guid? CallerId);

/// <summary>The decision log of one organization. Append only inside the unit of work; reads newest first.</summary>
public interface IDecisionStore
{
    Task AddAsync(DecisionRecord record, CancellationToken cancellationToken);

    /// <summary>Newest first; <paramref name="after"/> is the last id of the previous page (identifiers are time-ordered).</summary>
    Task<IReadOnlyList<DecisionLogItemDto>> ListAsync(Guid? after, int limit, CancellationToken cancellationToken);
}

/// <summary>
/// The <c>evaluate</c> API (FR-AZ-004, AS-AZ-17): a resource server asks whether <c>subject.id</c> may perform <c>action</c> on a resource. The subject's RBAC permission comes first
/// (deny when it is not held, or not known); then the published policies decide (<see cref="PolicyEngine"/>): deny wins, an allow policy that targets the request but does not
/// apply denies, and when no policy targets it the RBAC answer stands (spec 013 section 9, rule 2). Every decision is logged with the calling application.
/// </summary>
public sealed record EvaluateDecisionCommand(JsonElement Request) : ICommand<EvaluationDto>, IOrganizationScopedCommand;

public sealed class EvaluateDecisionHandler(
    IPolicyStore policies,
    IApplicationPermissionStore registry,
    ISubjectRoleDirectory roles,
    ICustomRoleStore customRoles,
    IDecisionStore decisions,
    IOrganizationContextAccessor context,
    ICurrentActor actor,
    TimeProvider time) : ICommandHandler<EvaluateDecisionCommand, EvaluationDto>
{
    public async Task<Result<EvaluationDto>> HandleAsync(EvaluateDecisionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var request = PolicyRequestReader.Read(command.Request, organization);
        if (request is null || !request.Attributes.TryGetValue("subject.id", out var idValue) || idValue.ValueKind != JsonValueKind.String || !Guid.TryParse(idValue.GetString(), out var subject))
        {
            return Result.Failure<EvaluationDto>(Error.Validation("decision.request_invalid", "A request names subject.id (a person of the organization), action and resource.type."));
        }

        var registered = (await registry.ListAsync(cancellationToken)).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var roleIds = await roles.RoleIdsAsync(organization, new EventActor("user", subject), cancellationToken);
        var held = RoleSet.WithBuiltIns(await customRoles.ListAsync(organization, cancellationToken), registered).EffectivePermissions(roleIds);
        var known = PermissionCatalogue.Exists(request.Permission) || registered.Contains(request.Permission);

        string decision;
        IReadOnlyList<string> reasons;
        IReadOnlyList<string> versions = [];
        if (!known || !held.Contains(request.Permission))
        {
            decision = "deny";
            reasons = ["rbac.not_held"];
        }
        else
        {
            var published = await policies.PublishedAsync(cancellationToken);
            var definitions = new List<PolicyDefinition>();
            var versionOf = new Dictionary<string, string>(StringComparer.Ordinal);
            var unreadable = false;
            foreach (var row in published)
            {
                if (PolicyDefinition.Parse(row.Definition, organization) is { IsSuccess: true } parsed)
                {
                    definitions.Add(parsed.Value);
                    versionOf[parsed.Value.Id] = $"{row.Key}@{row.Version}";
                }
                else
                {
                    unreadable = true;
                }
            }

            if (unreadable)
            {
                // A stored definition that no longer reads is a fault, not a permit (fail closed).
                decision = "deny";
                reasons = ["policy.unreadable"];
            }
            else
            {
                var verdict = PolicyEngine.Evaluate(definitions, request, time);
                decision = verdict.Decision == PolicyDecision.Deny ? "deny" : "allow";
                reasons = [verdict.Reason];
                versions = [.. verdict.Policies.Select(id => versionOf.GetValueOrDefault(id, id))];
            }
        }

        var id = Guid.CreateVersion7();
        await decisions.AddAsync(new DecisionRecord(id, organization, time.GetUtcNow(), subject, request.Permission, decision, reasons, versions, actor.Actor.Type, actor.Actor.Id), cancellationToken);
        return Result.Success(new EvaluationDto(id, decision, reasons, versions));
    }
}

/// <summary>Read side of the decision log (permission <c>decision.read</c>), newest first, 50 a page at most 200.</summary>
public sealed class DecisionQueries(IDecisionStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public async Task<Result<DecisionPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("decision.read", cancellationToken))
        {
            return Result.Failure<DecisionPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        Guid? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryReadCursor(cursor, out var parsed))
            {
                return Result.Failure<DecisionPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
            }

            after = parsed;
        }

        var size = Math.Clamp(limit ?? 50, 1, 200);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var items = await store.ListAsync(after, size + 1, cancellationToken);
            var page = items.Take(size).ToList();
            var next = items.Count > size ? Convert.ToBase64String(Encoding.UTF8.GetBytes(page[^1].DecisionId.ToString())) : null;
            return Result.Success(new DecisionPage(page, next));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static bool TryReadCursor(string cursor, out Guid id)
    {
        id = Guid.Empty;
        try
        {
            return Guid.TryParse(Encoding.UTF8.GetString(Convert.FromBase64String(cursor)), out id);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
