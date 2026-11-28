using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Create;

/// <summary>
/// FR-RLM-001: create an organization (platform administrators only, audited, idempotent). <c>OwnerEmail</c> is mandatory: that person is invited into the new organization and becomes its
/// <c>organization-owner</c> only by accepting. The one exception is the Platform Organization, which first-run setup creates through <see cref="OrganizationCreator"/>.
/// </summary>
public sealed record CreateOrganizationCommand(string? Name, string? Slug, string? PrimaryHostname, string? IdempotencyKey, string? OwnerEmail = null)
    : ICommand<OrganizationDto>, IPermissionGuarded, IAuditedCommand<OrganizationDto>, IIdempotentCommand
{
    public const string RequiredPermission = "organization.create";

    string IPermissionGuarded.Permission => RequiredPermission;

    string IAuditedCommand.AuditAction => "organization.create";

    AuditDetails IAuditedCommand<OrganizationDto>.Audit(OrganizationDto response, OrganizationId? organization) => AuditDetails.On("organization", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateOrganizationHandler(
    IOrganizationRepository repository,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<CreateOrganizationCommand, OrganizationDto>
{
    public async Task<Result<OrganizationDto>> HandleAsync(CreateOrganizationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var owner = Domain.OwnerEmail.Parse(command.OwnerEmail);
        return owner.IsFailure
            ? Result.Failure<OrganizationDto>(owner.Error)
            : await CreateAsync(command, allowedReservedSlug: null, owner.Value, cancellationToken);
    }

    /// <summary>
    /// Creates an organization; <paramref name="allowedReservedSlug"/> names the one reserved slug this call may use (the platform organization's <c>platform</c>), and
    /// <paramref name="ownerEmail"/> is null only for that organization.
    /// </summary>
    internal async Task<Result<OrganizationDto>> CreateAsync(CreateOrganizationCommand command, string? allowedReservedSlug, string? ownerEmail, CancellationToken cancellationToken)
    {
        var reserved = await repository.ReservedSlugsAsync(cancellationToken);
        var created = Organization.Create(
            OrganizationId.New(),
            command.Name,
            command.Slug,
            command.PrimaryHostname,
            slug => reserved.Contains(slug) && slug != allowedReservedSlug,
            clock.UtcNow,
            actor.Actor.Id);
        if (created.IsFailure)
        {
            return Result.Failure<OrganizationDto>(created.Error);
        }

        var organization = created.Value;
        if (await repository.SlugExistsAsync(organization.Slug.Value, cancellationToken))
        {
            return Result.Failure<OrganizationDto>(Error.Conflict("organization.slug_taken", "An organization or a tombstone already uses this slug."));
        }

        if (await repository.HostnameExistsAsync(organization.PrimaryHostname.Value, cancellationToken))
        {
            return Result.Failure<OrganizationDto>(Error.Conflict("organization.hostname_taken", "This hostname is already bound to an organization."));
        }

        await repository.AddAsync(organization, cancellationToken);
        if (ownerEmail is not null)
        {
            // The invitation is sent when the organization is Active (module 004 reacts to the status change); the address stays here and is in no event.
            await repository.AddOwnerInvitationAsync(organization.Id, ownerEmail, Guid.CreateVersion7(), clock.UtcNow, cancellationToken);
        }

        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                OrganizationEventTypes.Created,
                organization.Id,
                correlation.Id,
                actor.Actor,
                new OrganizationCreated(organization.Id.Value, organization.Slug.Value, organization.PrimaryHostname.Value, organization.Issuer.ToString()),
                clock),
            cancellationToken);
        await outbox.EnqueueAsync(
            EventEnvelope.Create(OrganizationEventTypes.ProvisioningRequested, organization.Id, correlation.Id, actor.Actor, new OrganizationProvisioningRequested(organization.Id.Value), clock),
            cancellationToken);
        return Result.Success(OrganizationMapper.ToDto(organization));
    }
}
