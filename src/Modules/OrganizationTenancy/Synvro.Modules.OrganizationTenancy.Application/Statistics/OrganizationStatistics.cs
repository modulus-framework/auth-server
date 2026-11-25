using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Statistics;

public sealed record OrganizationStatisticsDto(Guid OrganizationId, string Status, IReadOnlyDictionary<string, long> Counters, DateTimeOffset GeneratedAt);

/// <summary>
/// FR-RLM-007: statistics of the <b>current</b> organization. The query has no organization parameter, so one organization's administrator cannot ask for another's
/// (AS-RLM-12); counters come from the modules' contributors and are plain counts. A contributor that fails contributes nothing and is reported as unavailable, so a
/// failing module does not hide the others.
/// </summary>
public sealed class OrganizationStatisticsReader(
    IOrganizationContextAccessor context,
    IEnumerable<IOrganizationStatisticsContributor> contributors,
    IOrganizationRepository repository,
    IPermissionAuthorizer authorizer,
    IUnitOfWork unitOfWork,
    IClock clock)
{
    public async Task<Result<OrganizationStatisticsDto>> GetAsync(CancellationToken cancellationToken)
    {
        var id = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        if (!await authorizer.IsAllowedAsync("organization.read", cancellationToken))
        {
            return Result.Failure<OrganizationStatisticsDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var organization = await repository.FindAsync(id, cancellationToken);
            if (organization is null)
            {
                return Result.Failure<OrganizationStatisticsDto>(Error.NotFound("organization.not_found", "No such organization."));
            }

            var counters = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var contributor in contributors)
            {
                try
                {
                    foreach (var (name, value) in await contributor.GetCountersAsync(id, cancellationToken))
                    {
                        counters[name] = value;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    counters[$"unavailable.{contributor.GetType().Name}"] = 1;
                }
            }

            return Result.Success(new OrganizationStatisticsDto(id.Value, organization.Status.ToString(), counters, clock.UtcNow));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
