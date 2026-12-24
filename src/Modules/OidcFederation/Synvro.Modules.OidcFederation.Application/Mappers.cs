using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OidcFederation.Domain;

namespace Synvro.Modules.OidcFederation.Application;

public sealed record MappersDto(IReadOnlyList<ClaimMapper> Mappers);

/// <summary>Replaces a provider's claim mappers (FR-FED-006). Step-up: it decides what a provider may write about people.</summary>
public sealed record PutMappersCommand(string Alias, IReadOnlyList<ClaimMapperInput>? Mappers)
    : ICommand<MappersDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<MappersDto>
{
    string IPermissionGuarded.Permission => "idp.manage";

    string IAuditedCommand.AuditAction => "idp.mappers_update";

    AuditDetails IAuditedCommand<MappersDto>.Audit(MappersDto response, OrganizationId? organization) => AuditDetails.On("identity-provider", Alias);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class PutMappersHandler(IProviderStore providers, IOrganizationContextAccessor context) : ICommandHandler<PutMappersCommand, MappersDto>
{
    public async Task<Result<MappersDto>> HandleAsync(PutMappersCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var mappers = ClaimMapper.Validate(command.Mappers);
        if (mappers.IsFailure)
        {
            return Result.Failure<MappersDto>(mappers.Error);
        }

        if (await providers.FindAsync(command.Alias, forUpdate: true, cancellationToken) is not { } current)
        {
            return Result.Failure<MappersDto>(ProviderErrors.NotFound);
        }

        await providers.ReplaceMappersAsync(organization, current.Provider.Id, mappers.Value, cancellationToken);
        return Result.Success(new MappersDto(mappers.Value));
    }
}
