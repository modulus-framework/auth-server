using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Application.ApplicationPermissions;

public sealed record ApplicationPermissionDto(string Key, string? Description, Guid? ApplicationId);

/// <summary>Application permissions of one organization (FR-AZ-006). Read and written inside the caller's unit of work; row-level security keeps to the organization.</summary>
public interface IApplicationPermissionStore
{
    /// <summary>The registered keys of the current organization.</summary>
    Task<IReadOnlyList<PermissionRegistration>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Stores a registration; false when the key is already registered in the organization.</summary>
    Task<bool> AddAsync(Guid organization, PermissionRegistration permission, CancellationToken cancellationToken);

    /// <summary>Removes a registration; false when it does not exist.</summary>
    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>The keys an organization registered, read before any unit of work exists (the authorizer and the grant ceiling need them). Read-only and organization-bound.</summary>
public interface IRegisteredPermissionReader
{
    Task<IReadOnlySet<string>> KeysAsync(Guid organizationId, CancellationToken cancellationToken);
}

internal static class ApplicationPermissionMapper
{
    public static ApplicationPermissionDto ToDto(PermissionRegistration p) => new(p.Key, p.Description, p.ApplicationId);
}

/// <summary>FR-AZ-006, AS-AZ-14, AS-AZ-15: register a permission for the organization's applications and roles.</summary>
public sealed record CreateApplicationPermissionCommand(string? Key, string? Description, Guid? ApplicationId, string? IdempotencyKey)
    : ICommand<ApplicationPermissionDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ApplicationPermissionDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "permission.manage";

    string IAuditedCommand.AuditAction => "permission.create";

    AuditDetails IAuditedCommand<ApplicationPermissionDto>.Audit(ApplicationPermissionDto response, OrganizationId? organization) => AuditDetails.On("permission", response.Key);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateApplicationPermissionHandler(IApplicationPermissionStore store, IOrganizationContextAccessor context) : ICommandHandler<CreateApplicationPermissionCommand, ApplicationPermissionDto>
{
    public async Task<Result<ApplicationPermissionDto>> HandleAsync(CreateApplicationPermissionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var created = PermissionRegistration.Create(command.Key, command.Description, command.ApplicationId);
        if (created.IsFailure)
        {
            return Result.Failure<ApplicationPermissionDto>(created.Error);
        }

        if ((await store.ListAsync(cancellationToken)).Count >= PermissionRegistration.MaxPerOrganization)
        {
            return Result.Failure<ApplicationPermissionDto>(Error.Validation("permission.limit", $"An organization registers at most {PermissionRegistration.MaxPerOrganization} permissions."));
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        return await store.AddAsync(organization, created.Value, cancellationToken)
            ? Result.Success(ApplicationPermissionMapper.ToDto(created.Value))
            : Result.Failure<ApplicationPermissionDto>(Error.Conflict("permission.key_taken", "This permission is already registered in the organization."));
    }
}

/// <summary>FR-AZ-006, AS-AZ-16: remove a registered permission. Refused while a custom role still holds it, so no role keeps a grant nothing answers for.</summary>
public sealed record DeleteApplicationPermissionCommand(string Key)
    : ICommand<ApplicationPermissionDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ApplicationPermissionDto>
{
    string IPermissionGuarded.Permission => "permission.manage";

    string IAuditedCommand.AuditAction => "permission.delete";

    AuditDetails IAuditedCommand<ApplicationPermissionDto>.Audit(ApplicationPermissionDto response, OrganizationId? organization) => AuditDetails.On("permission", Key);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("permission", Key);
}

public sealed class DeleteApplicationPermissionHandler(IApplicationPermissionStore store, ICustomRoleStore customRoles, IOrganizationContextAccessor context)
    : ICommandHandler<DeleteApplicationPermissionCommand, ApplicationPermissionDto>
{
    public async Task<Result<ApplicationPermissionDto>> HandleAsync(DeleteApplicationPermissionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var registered = (await store.ListAsync(cancellationToken)).FirstOrDefault(p => p.Key == command.Key);
        if (registered is null)
        {
            return Result.Failure<ApplicationPermissionDto>(Error.NotFound("permission.not_found", "No such permission."));
        }

        if ((await customRoles.ListAsync(organization, cancellationToken)).Any(role => role.Permissions.Contains(command.Key)))
        {
            return Result.Failure<ApplicationPermissionDto>(Error.Conflict("permission.in_use", "A custom role still holds this permission; remove it from the role first."));
        }

        return await store.DeleteAsync(command.Key, cancellationToken)
            ? Result.Success(ApplicationPermissionMapper.ToDto(registered))
            : Result.Failure<ApplicationPermissionDto>(Error.NotFound("permission.not_found", "No such permission."));
    }
}

/// <summary>Read side of application permissions (permission <c>role.read</c>, as the contract's list route says). A registry of at most 200, so one page.</summary>
public sealed class ApplicationPermissionQueries(IApplicationPermissionStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public async Task<Result<IReadOnlyList<ApplicationPermissionDto>>> ListAsync(CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("role.read", cancellationToken))
        {
            return Result.Failure<IReadOnlyList<ApplicationPermissionDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            IReadOnlyList<ApplicationPermissionDto> items = [.. (await store.ListAsync(cancellationToken)).OrderBy(p => p.Key, StringComparer.Ordinal).Select(ApplicationPermissionMapper.ToDto)];
            return Result.Success(items);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
