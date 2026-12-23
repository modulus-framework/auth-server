using System.Security.Cryptography;
using System.Text;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OidcFederation.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.OidcFederation.Application;

/// <summary>Listing and removing a person's links (FR-FED-004). Runs inside the caller's transaction.</summary>
public sealed class LinkRemoval(ISignInStore store, IFederatedUsers users)
{
    public async Task<IReadOnlyList<LinkedAccount>> ListAsync(Guid userId, CancellationToken cancellationToken) =>
        [.. (await store.LinksOfAsync(userId, forUpdate: false, cancellationToken)).Select(View)];

    public async Task<(UnlinkOutcome Outcome, LinkedAccount? Removed)> UnlinkAsync(Guid organizationId, Guid userId, Guid linkId, CancellationToken cancellationToken)
    {
        var links = await store.LinksOfAsync(userId, forUpdate: true, cancellationToken);
        if (links.FirstOrDefault(l => l.Id == linkId) is not { } link)
        {
            return (UnlinkOutcome.NotFound, null);
        }

        if (links.Count == 1 && !await users.HasPasswordAsync(organizationId, userId, cancellationToken))
        {
            return (UnlinkOutcome.LastCredential, null);
        }

        await store.RemoveLinkAsync(userId, linkId, cancellationToken);
        return (UnlinkOutcome.Unlinked, View(link));
    }

    // The subject is the provider's name for the person; a hash is enough to tell two accounts apart.
    private static LinkedAccount View(ExternalAccount link) =>
        new(link.Id, link.Alias, link.DisplayName, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(link.Subject))), link.LinkedAt);

    public static Error NotFound => Error.NotFound("federation.link_not_found", "No such linked account.");

    public static Error LastCredential => Error.Conflict("federation.last_credential", "This is the only way to sign in to the account. Set a password first.");
}

/// <inheritdoc cref="IAccountLinks"/>
public sealed class AccountLinks(LinkRemoval links, IAuditWriter audit, ICorrelationContext correlation, IClock clock, IUnitOfWork unitOfWork) : IAccountLinks
{
    public async Task<IReadOnlyList<LinkedAccount>> ListAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await links.ListAsync(userId, cancellationToken);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<UnlinkOutcome> UnlinkAsync(Guid organizationId, Guid userId, Guid linkId, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var (outcome, _) = await links.UnlinkAsync(organizationId, userId, linkId, cancellationToken);
            if (outcome == UnlinkOutcome.Unlinked)
            {
                await audit.WriteAsync(new AuditRecord("federation.account_unlinked", new OrganizationId(organizationId), new EventActor("user", userId), correlation.Id, clock.UtcNow,
                    new AuditTarget("user", userId.ToString())), cancellationToken);
            }

            await unitOfWork.CommitAsync(cancellationToken);
            return outcome;
        }
        catch
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            throw;
        }
    }
}

/// <summary>What an administrator sees of one person's links.</summary>
public sealed record LinkedAccountList(IReadOnlyList<LinkedAccount> Items, string? NextCursor);

public sealed class LinkQueries(LinkRemoval links, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public async Task<Result<LinkedAccountList>> ListAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("user.read", cancellationToken))
        {
            return Result.Failure<LinkedAccountList>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return Result.Success(new LinkedAccountList(await links.ListAsync(userId, cancellationToken), null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}

/// <summary>An administrator removes a person's link (FR-FED-004).</summary>
public sealed record UnlinkAccountCommand(Guid UserId, Guid LinkId)
    : ICommand<LinkedAccount>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<LinkedAccount>
{
    string IPermissionGuarded.Permission => "user.update";

    string IAuditedCommand.AuditAction => "federation.account_unlink";

    AuditDetails IAuditedCommand<LinkedAccount>.Audit(LinkedAccount response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

public sealed class UnlinkAccountHandler(LinkRemoval links, IOrganizationContextAccessor context) : ICommandHandler<UnlinkAccountCommand, LinkedAccount>
{
    public async Task<Result<LinkedAccount>> HandleAsync(UnlinkAccountCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var (outcome, removed) = await links.UnlinkAsync(organization, command.UserId, command.LinkId, cancellationToken);
        return outcome switch
        {
            UnlinkOutcome.Unlinked => Result.Success(removed!),
            UnlinkOutcome.LastCredential => Result.Failure<LinkedAccount>(LinkRemoval.LastCredential),
            _ => Result.Failure<LinkedAccount>(LinkRemoval.NotFound),
        };
    }
}
