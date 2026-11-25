using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Create;

/// <summary>FR-RLM-001: create an organization (platform administrators only, audited, idempotent).</summary>
public sealed record CreateOrganizationCommand(string? Name, string? Slug, string? PrimaryHostname, string? IdempotencyKey)
    : ICommand<OrganizationDto>, IPermissionGuarded, IAuditedCommand, IIdempotentCommand
{
    public const string RequiredPermission = "organization.create";

    string IPermissionGuarded.Permission => RequiredPermission;

    string IAuditedCommand.AuditAction => "organization.create";
}

public sealed class CreateOrganizationHandler(
    IOrganizationRepository repository,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<CreateOrganizationCommand, OrganizationDto>
{
    public Task<Result<OrganizationDto>> HandleAsync(CreateOrganizationCommand command, CancellationToken cancellationToken) =>
        CreateAsync(command, allowedReservedSlug: null, cancellationToken);

    /// <summary>Creates an organization; <paramref name="allowedReservedSlug"/> names the one reserved slug this call may use (the platform organization's <c>platform</c>).</summary>
    public async Task<Result<OrganizationDto>> CreateAsync(CreateOrganizationCommand command, string? allowedReservedSlug, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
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
