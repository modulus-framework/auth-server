using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>
/// FR-USR-003, forced change (AS-USR-41): an administrator marks a user's password, so that it is replaced before the next sign-in completes. All the user's sessions and refresh tokens
/// end before the mark is saved and again after it. Allowed on one's own account. No email is sent (owner decision 2026-12-01).
/// </summary>
public sealed record RequirePasswordChangeCommand(Guid UserId)
    : ICommand<PasswordChangeRequiredDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<PasswordChangeRequiredDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "user.require_password_change";

    string IAuditedCommand.AuditAction => "user.password.require_change";

    AuditDetails IAuditedCommand<PasswordChangeRequiredDto>.Audit(PasswordChangeRequiredDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

/// <summary>Sessions and tokens belong to other modules, so one transaction cannot hold them and the mark. Both services are required: without them the command fails.</summary>
public sealed class RequirePasswordChangeHandler(
    IUserStore store,
    IOrganizationContextAccessor context,
    ISessionService sessions,
    IUserTokenRevoker tokens) : ICommandHandler<RequirePasswordChangeCommand, PasswordChangeRequiredDto>
{
    public async Task<Result<PasswordChangeRequiredDto>> HandleAsync(RequirePasswordChangeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        // Row-level security: a user of another organization is not found.
        if (await store.FindAsync(command.UserId, cancellationToken) is null)
        {
            return Result.Failure<PasswordChangeRequiredDto>(Error.NotFound("user.not_found", "No such user."));
        }

        if (!await store.HasPasswordAsync(command.UserId, cancellationToken))
        {
            return NoPassword();
        }

        // First pass: should saving the mark fail, the user is only signed out.
        await sessions.RevokeAllForUserAsync(organization, command.UserId, cancellationToken);
        await tokens.RevokeForUserAsync(organization, command.UserId, cancellationToken);
        return await store.RequirePasswordChangeAsync(command.UserId, cancellationToken)
            ? Result.Success(new PasswordChangeRequiredDto(command.UserId))
            : NoPassword();
    }

    private static Result<PasswordChangeRequiredDto> NoPassword() =>
        Result.Failure<PasswordChangeRequiredDto>(Error.Conflict("user.no_password", "The user has no password to change."));
}

/// <summary>Second pass, once the mark is committed: whatever was started with the old password since the first. Should it fail, sending the command again ends it.</summary>
public sealed class EndAccessAfterRequiringAChange(IOrganizationContextAccessor context, ISessionService sessions, IUserTokenRevoker tokens) : IAfterCommit<RequirePasswordChangeCommand>
{
    public async Task RunAsync(RequirePasswordChangeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        await sessions.RevokeAllForUserAsync(organization, command.UserId, cancellationToken);
        await tokens.RevokeForUserAsync(organization, command.UserId, cancellationToken);
    }
}
