using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Application.Erasure;

public sealed record ErasureCompletion(Guid OrganizationId, string Slug, DateTimeOffset SlugReservedUntil);

/// <summary>
/// FR-RLM-010 (5): the end of an erasure. It succeeds only when every step is recorded and the final check finds nothing left; then, in one transaction, the organization becomes
/// <c>Deleted</c>: module 001's rows go, the tombstone and the slug reservation are written and <c>organization.deleted</c> is published. A system command, never an HTTP endpoint.
/// </summary>
public sealed record CompleteErasureCommand(Guid TargetOrganizationId) : ICommand<ErasureCompletion>, ISystemCommand, IAuditedCommand<ErasureCompletion>
{
    string IAuditedCommand.AuditAction => "organization.erasure.complete";

    AuditDetails IAuditedCommand<ErasureCompletion>.Audit(ErasureCompletion response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

public sealed class CompleteErasureHandler(
    IOrganizationRepository repository,
    IErasureVerifier verifier,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    OrganizationLifecycleOptions options,
    OrganizationResolver resolver) : ICommandHandler<CompleteErasureCommand, ErasureCompletion>
{
    public async Task<Result<ErasureCompletion>> HandleAsync(CompleteErasureCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = await repository.LockAsync(new(command.TargetOrganizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<ErasureCompletion>(Error.NotFound("organization.not_found", "No such organization."));
        }

        var now = clock.UtcNow;
        var marked = organization.MarkDeleted(now);
        if (marked.IsFailure)
        {
            return Result.Failure<ErasureCompletion>(marked.Error);
        }

        // Under the lock, immediately before the rows go. It reads over the eraser's own connection and changes nothing of the organization's row.
        var outstanding = await verifier.OutstandingAsync(command.TargetOrganizationId, cancellationToken);
        if (outstanding.Count > 0)
        {
            return Result.Failure<ErasureCompletion>(Error.Conflict("organization.erasure_incomplete", "The erasure is not complete: " + string.Join("; ", outstanding) + "."));
        }

        var reservedUntil = now.AddDays(options.SlugReservationDays);
        await repository.DeleteWithTombstoneAsync(organization, reservedUntil, cancellationToken);
        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                OrganizationEventTypes.Deleted,
                organization.Id,
                correlation.Id,
                actor.Actor,
                new OrganizationDeleted(organization.Id.Value, organization.Slug.Value, reservedUntil),
                clock),
            cancellationToken);
        resolver.Invalidate(organization.Id.Value);
        return Result.Success(new ErasureCompletion(organization.Id.Value, organization.Slug.Value, reservedUntil));
    }
}
