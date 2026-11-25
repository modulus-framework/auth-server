using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>For hosts without module 004 whose role subjects are not rows in the users table: everyone can sign in. The real directory is tested in <c>OwnerProtectionTests</c>.</summary>
internal sealed class EveryoneActive : IActiveUserDirectory
{
    public Task<IReadOnlySet<Guid>> ActiveAmongAsync(Guid organizationId, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<Guid>>(userIds.ToHashSet());
}

/// <summary>For hosts without module 013: nobody is an owner, so users can be disabled.</summary>
internal sealed class NoOwners : IOrganizationOwnerDirectory
{
    public Task<IReadOnlyList<Guid>> UserOwnersAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([]);
}
