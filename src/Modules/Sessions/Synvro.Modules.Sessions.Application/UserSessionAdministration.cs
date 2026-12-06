using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.Sessions.Application;

public sealed record UserSessionPage(IReadOnlyList<UserSession> Items, Guid? Next);

public sealed record RevokedUserSession(Guid SessionId);

public sealed record RevokedUserSessions(Guid UserId);

/// <summary>
/// FR-SES-003, AS-SES-22: an administrator ends one session of a user. Step-up, as for every action that ends a user's access. For a session of that user that had already ended it
/// succeeds and ends whatever tokens are still left under it, so that a request repeated after a failure finishes the job.
/// </summary>
public sealed record RevokeUserSessionCommand(Guid UserId, Guid SessionId)
    : ICommand<RevokedUserSession>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<RevokedUserSession>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "session.revoke";

    string IAuditedCommand.AuditAction => "session.revoke";

    AuditDetails IAuditedCommand<RevokedUserSession>.Audit(RevokedUserSession response, OrganizationId? organization) => AuditDetails.On("session", SessionId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("session", SessionId);
}

/// <summary>FR-SES-003, AS-SES-23: every session and every token family of a user ends, <c>offline_access</c> included. The user may sign in again.</summary>
public sealed record RevokeAllUserSessionsCommand(Guid UserId)
    : ICommand<RevokedUserSessions>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<RevokedUserSessions>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "session.revoke";

    string IAuditedCommand.AuditAction => "session.revoke_all";

    AuditDetails IAuditedCommand<RevokedUserSessions>.Audit(RevokedUserSessions response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

internal static class SessionErrors
{
    public static Error NoSuchUser => Error.NotFound("user.not_found", "No such user.");

    public static Error NoSuchSession => Error.NotFound("session.not_found", "No such session.");
}

/// <summary>Sessions and tokens commit on their own (they belong to other modules too). Each ended session is audited with it; the command's record names the administrator.</summary>
public sealed class RevokeUserSessionHandler(IOrganizationContextAccessor context, IUserDirectory users, IUserSessionAdministration sessions, ISessionTokenRevoker tokens)
    : ICommandHandler<RevokeUserSessionCommand, RevokedUserSession>
{
    public async Task<Result<RevokedUserSession>> HandleAsync(RevokeUserSessionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await users.ExistsAsync(organization, command.UserId, cancellationToken))
        {
            return Result.Failure<RevokedUserSession>(SessionErrors.NoSuchUser);
        }

        if (!await sessions.EndForUserAsync(organization, command.UserId, command.SessionId, cancellationToken))
        {
            return Result.Failure<RevokedUserSession>(SessionErrors.NoSuchSession);
        }

        await tokens.RevokeForSessionAsync(organization, command.SessionId, cancellationToken);
        return Result.Success(new RevokedUserSession(command.SessionId));
    }
}

public sealed class RevokeAllUserSessionsHandler(IOrganizationContextAccessor context, IUserDirectory users, ISessionService sessions, IUserTokenRevoker tokens)
    : ICommandHandler<RevokeAllUserSessionsCommand, RevokedUserSessions>
{
    public async Task<Result<RevokedUserSessions>> HandleAsync(RevokeAllUserSessionsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await users.ExistsAsync(organization, command.UserId, cancellationToken))
        {
            return Result.Failure<RevokedUserSessions>(SessionErrors.NoSuchUser);
        }

        await sessions.RevokeAllForUserAsync(organization, command.UserId, cancellationToken);
        await tokens.RevokeForUserAsync(organization, command.UserId, cancellationToken);
        return Result.Success(new RevokedUserSessions(command.UserId));
    }
}

/// <summary>Read side (permission <c>session.read</c>, AS-SES-21).</summary>
public sealed class UserSessionQueries(IOrganizationContextAccessor context, IPermissionAuthorizer authorizer, IUserDirectory users, IUserSessionAdministration sessions)
{
    public const int MaxPageSize = 200;

    public async Task<Result<UserSessionPage>> ListAsync(Guid userId, Guid? before, int? limit, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("session.read", cancellationToken))
        {
            return Result.Failure<UserSessionPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (!await users.ExistsAsync(organization, userId, cancellationToken))
        {
            return Result.Failure<UserSessionPage>(SessionErrors.NoSuchUser);
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        var rows = await sessions.ListLiveAsync(organization, userId, before, size + 1, cancellationToken);
        var items = rows.Take(size).ToList();
        return Result.Success(new UserSessionPage(items, rows.Count > size ? items[^1].Id : null));
    }
}
