using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;

namespace Synvro.Modules.OrganizationTenancy.Application.Erasure;

public sealed record StartedErasure(Guid OrganizationId, DateTimeOffset StartedAt);

/// <summary>FR-RLM-010 (1): the point of no return, issued by the Worker where erasure is switched on. A system command, never an HTTP endpoint. Its audit record is the platform trail's record of the start.</summary>
public sealed record StartErasureCommand(Guid TargetOrganizationId) : ICommand<StartedErasure>, ISystemCommand, IAuditedCommand<StartedErasure>
{
    string IAuditedCommand.AuditAction => "organization.erasure.start";

    AuditDetails IAuditedCommand<StartedErasure>.Audit(StartedErasure response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

public sealed class StartErasureHandler(IOrganizationRepository repository, IClock clock, OrganizationResolver resolver) : ICommandHandler<StartErasureCommand, StartedErasure>
{
    public async Task<Result<StartedErasure>> HandleAsync(StartErasureCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = await repository.LockAsync(new(command.TargetOrganizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<StartedErasure>(Error.NotFound("organization.not_found", "No such organization."));
        }

        if (organization.Slug.Value == Create.OrganizationCreator.PlatformSlug)
        {
            return Result.Failure<StartedErasure>(Error.Conflict("organization.platform_protected", "The Platform Organization is never erased."));
        }

        var started = organization.StartErasure(clock.UtcNow);
        if (started.IsFailure)
        {
            return Result.Failure<StartedErasure>(started.Error);
        }

        await repository.UpdateErasureAsync(organization, cancellationToken);
        resolver.Invalidate(organization.Id.Value);
        return Result.Success(new StartedErasure(organization.Id.Value, organization.ErasureStartedAt!.Value));
    }
}
