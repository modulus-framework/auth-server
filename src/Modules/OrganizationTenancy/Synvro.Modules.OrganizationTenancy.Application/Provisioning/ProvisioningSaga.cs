using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.OrganizationTenancy.Application.Provisioning;

public enum ProvisioningState
{
    /// <summary>Waiting for more steps.</summary>
    InProgress,

    /// <summary>A step failed and will be retried.</summary>
    Retrying,

    /// <summary>All steps are done; the organization is Active.</summary>
    Active,

    /// <summary>The saga gave up and removed everything it created (FR-RLM-002).</summary>
    Compensated,
}

public sealed record ProvisioningOutcome(Guid OrganizationId, ProvisioningState State);

/// <summary>
/// FR-RLM-002: another module (006 keys, 013 roles, ...) reports that its provisioning step is done. System command, idempotent: reporting a step twice, or after
/// activation, changes nothing. When every step before <c>activate</c> is done, the organization becomes <c>Active</c>, never earlier (AS-RLM-03).
/// </summary>
public sealed record CompleteProvisioningStepCommand(Guid TargetOrganizationId, string? Step) : ICommand<ProvisioningOutcome>, ISystemCommand, IAuditedCommand<ProvisioningOutcome>
{
    string IAuditedCommand.AuditAction => "organization.provisioning_step";

    AuditDetails IAuditedCommand<ProvisioningOutcome>.Audit(ProvisioningOutcome response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>FR-RLM-002: a module reports that its step failed. Retried up to <see cref="ProvisioningPlan.MaxAttempts"/> times, then compensated.</summary>
public sealed record FailProvisioningStepCommand(Guid TargetOrganizationId, string? Step, string? Error) : ICommand<ProvisioningOutcome>, ISystemCommand, IAuditedCommand<ProvisioningOutcome>
{
    string IAuditedCommand.AuditAction => "organization.provisioning_failure";

    AuditDetails IAuditedCommand<ProvisioningOutcome>.Audit(ProvisioningOutcome response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

public sealed class CompleteProvisioningStepHandler(
    IOrganizationRepository repository,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    OrganizationResolver resolver) : ICommandHandler<CompleteProvisioningStepCommand, ProvisioningOutcome>
{
    public async Task<Result<ProvisioningOutcome>> HandleAsync(CompleteProvisioningStepCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!ProvisioningPlan.IsExternal(command.Step))
        {
            return Result.Failure<ProvisioningOutcome>(Error.Validation("organization.provisioning_step_invalid", "Unknown provisioning step, or a step this module owns."));
        }

        var organization = await repository.FindAsync(new(command.TargetOrganizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<ProvisioningOutcome>(Error.NotFound("organization.not_found", "No such organization."));
        }

        if (organization.Status != OrganizationStatus.Provisioning)
        {
            return Result.Success(new ProvisioningOutcome(organization.Id.Value, organization.Status == OrganizationStatus.Active ? ProvisioningState.Active : ProvisioningState.InProgress));
        }

        var now = clock.UtcNow;
        await repository.SetProvisioningStepAsync(organization.Id, command.Step!, ProvisioningStepState.Done, null, now, cancellationToken);
        var steps = await repository.GetProvisioningStepsAsync(organization.Id, cancellationToken);
        if (!ProvisioningPlan.ReadyToActivate(steps))
        {
            return Result.Success(new ProvisioningOutcome(organization.Id.Value, ProvisioningState.InProgress));
        }

        var activated = organization.CompleteProvisioning(now);
        if (activated.IsFailure)
        {
            return Result.Failure<ProvisioningOutcome>(activated.Error);
        }

        await repository.UpdateStatusAsync(organization, cancellationToken);
        await repository.SetProvisioningStepAsync(organization.Id, ProvisioningPlan.Activate, ProvisioningStepState.Done, null, now, cancellationToken);
        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                OrganizationEventTypes.StatusChanged,
                organization.Id,
                correlation.Id,
                actor.Actor,
                new OrganizationStatusChanged(organization.Id.Value, nameof(OrganizationStatus.Provisioning), nameof(OrganizationStatus.Active), null),
                clock),
            cancellationToken);
        resolver.Invalidate(organization.Id.Value);
        return Result.Success(new ProvisioningOutcome(organization.Id.Value, ProvisioningState.Active));
    }
}

public sealed class FailProvisioningStepHandler(
    IOrganizationRepository repository,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    OrganizationResolver resolver) : ICommandHandler<FailProvisioningStepCommand, ProvisioningOutcome>
{
    private const int MaxErrorLength = 200;

    public async Task<Result<ProvisioningOutcome>> HandleAsync(FailProvisioningStepCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!ProvisioningPlan.IsExternal(command.Step))
        {
            return Result.Failure<ProvisioningOutcome>(Error.Validation("organization.provisioning_step_invalid", "Unknown provisioning step, or a step this module owns."));
        }

        var organization = await repository.FindAsync(new(command.TargetOrganizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<ProvisioningOutcome>(Error.NotFound("organization.not_found", "No such organization."));
        }

        if (organization.Status != OrganizationStatus.Provisioning)
        {
            return Result.Success(new ProvisioningOutcome(organization.Id.Value, organization.Status == OrganizationStatus.Active ? ProvisioningState.Active : ProvisioningState.InProgress));
        }

        var now = clock.UtcNow;
        var error = command.Error is { Length: > MaxErrorLength } text ? text[..MaxErrorLength] : command.Error;
        await repository.SetProvisioningStepAsync(organization.Id, command.Step!, ProvisioningStepState.Failed, error, now, cancellationToken);
        var steps = await repository.GetProvisioningStepsAsync(organization.Id, cancellationToken);
        var attempts = steps.First(s => s.Name == command.Step).Attempts;
        if (attempts < ProvisioningPlan.MaxAttempts)
        {
            await outbox.EnqueueAsync(
                EventEnvelope.Create(OrganizationEventTypes.ProvisioningRequested, organization.Id, correlation.Id, actor.Actor, new OrganizationProvisioningRequested(organization.Id.Value), clock),
                cancellationToken);
            return Result.Success(new ProvisioningOutcome(organization.Id.Value, ProvisioningState.Retrying));
        }

        // Compensation: tell the modules that completed a step to undo it, then remove every row this module created.
        var toCompensate = steps.Where(s => s.State == ProvisioningStepState.Done && ProvisioningPlan.IsExternal(s.Name)).Select(s => s.Name).ToList();
        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                OrganizationEventTypes.ProvisioningFailed,
                organization.Id,
                correlation.Id,
                actor.Actor,
                new OrganizationProvisioningFailed(organization.Id.Value, command.Step!, toCompensate),
                clock),
            cancellationToken);
        await repository.DiscardAsync(organization, cancellationToken);
        resolver.Invalidate(organization.Id.Value);
        return Result.Success(new ProvisioningOutcome(organization.Id.Value, ProvisioningState.Compensated));
    }
}
