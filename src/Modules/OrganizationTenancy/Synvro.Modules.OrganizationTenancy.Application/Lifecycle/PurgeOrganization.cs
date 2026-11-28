using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.OrganizationTenancy.Application.Lifecycle;

public sealed record PurgeResult(Guid OrganizationId, string Slug, DateTimeOffset SlugReservedUntil);

/// <summary>
/// AS-RLM-07: the hard delete after the grace period. System command (no step-up: it is the scheduled job, the owner already confirmed with <c>:delete</c>).
/// Removes the organization row, writes the tombstone, reserves the slug and publishes <c>organization.deleted</c>; the other modules destroy their data and,
/// last, the keys when they consume it.
/// </summary>
public sealed record PurgeOrganizationCommand(Guid TargetOrganizationId) : ICommand<PurgeResult>, ISystemCommand, IAuditedCommand<PurgeResult>
{
    string IAuditedCommand.AuditAction => "organization.purge";

    AuditDetails IAuditedCommand<PurgeResult>.Audit(PurgeResult response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

public sealed class PurgeOrganizationHandler(
    IOrganizationRepository repository,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    OrganizationLifecycleOptions options,
    OrganizationResolver resolver) : ICommandHandler<PurgeOrganizationCommand, PurgeResult>
{
    public async Task<Result<PurgeResult>> HandleAsync(PurgeOrganizationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = await repository.FindAsync(new(command.TargetOrganizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<PurgeResult>(Error.NotFound("organization.not_found", "No such organization."));
        }

        var now = clock.UtcNow;
        var marked = organization.MarkDeleted(now);
        if (marked.IsFailure)
        {
            return Result.Failure<PurgeResult>(marked.Error);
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
        return Result.Success(new PurgeResult(organization.Id.Value, organization.Slug.Value, reservedUntil));
    }
}

/// <summary>
/// Runs the purge for every organization whose grace period has elapsed. The list is read in its own unit of work and every purge runs as its own command in its own scope
/// (one transaction each), so a failure leaves the others untouched.
/// </summary>
public sealed class OrganizationPurgeJob(IServiceScopeFactory scopes, IClock clock)
{
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> due;
        await using (var listScope = scopes.CreateAsyncScope())
        {
            var uow = listScope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await uow.BeginAsync(cancellationToken);
            try
            {
                due = await listScope.ServiceProvider.GetRequiredService<IOrganizationRepository>().DueForDeletionAsync(clock.UtcNow, cancellationToken);
            }
            finally
            {
                await uow.RollbackAsync(cancellationToken);
            }
        }

        var purged = 0;
        foreach (var id in due)
        {
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new PurgeOrganizationCommand(id), cancellationToken);
            if (result.IsSuccess)
            {
                purged++;
            }
        }

        return purged;
    }
}
