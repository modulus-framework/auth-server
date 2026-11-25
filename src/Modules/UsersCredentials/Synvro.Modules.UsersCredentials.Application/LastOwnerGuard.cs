using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>
/// Owner decision 2026-11-25, FR-PLT-003: the last <c>organization-owner</c> and the last platform owner who can sign in cannot be disabled. Only <c>Active</c> users count, so a suspended
/// second owner does not make the first one dispensable. Without module 013 nothing is disabled (fail closed); without module 002 there are no platform owners.
/// </summary>
public sealed class LastOwnerGuard(IOwnershipLock ownership, IEnumerable<IOrganizationOwnerDirectory> organizationOwners, IEnumerable<IPlatformOwnerDirectory> platformOwners, IActiveUserDirectory users)
{
    /// <summary>Refuses (409 <c>owner.last_owner</c>) when the user is an owner and no other owner of that kind can sign in. Takes the ownership lock until the unit of work ends.</summary>
    public async Task<Result> EnsureAnotherOwnerAsync(Guid organizationId, Guid leavingUserId, CancellationToken cancellationToken)
    {
        if (organizationOwners.FirstOrDefault() is not { } owners)
        {
            return Result.Failure(Error.Unavailable("owner.check_unavailable", "Ownership cannot be checked now, so the user was not changed."));
        }

        await ownership.AcquireAsync(cancellationToken);
        if (await IsLastAsync(await owners.UserOwnersAsync(organizationId, cancellationToken)))
        {
            return Result.Failure(Error.Conflict("owner.last_owner", "The organization must keep an owner who can sign in."));
        }

        foreach (var directory in platformOwners)
        {
            if (await IsLastAsync(await directory.OwnersAsync(organizationId, cancellationToken)))
            {
                return Result.Failure(Error.Conflict("owner.last_owner", "The platform must keep an owner who can sign in."));
            }
        }

        return Result.Success();

        async Task<bool> IsLastAsync(IReadOnlyList<Guid> holders)
        {
            if (!holders.Contains(leavingUserId))
            {
                return false;
            }

            var others = holders.Where(h => h != leavingUserId).ToArray();
            return others.Length == 0 || (await users.ActiveAmongAsync(organizationId, others, cancellationToken)).Count == 0;
        }
    }
}
