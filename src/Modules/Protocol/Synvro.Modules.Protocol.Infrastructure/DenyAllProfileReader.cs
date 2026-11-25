using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Default until module 004 is registered: no profile, so tokens carry the subject only.</summary>
internal sealed class DenyAllProfileReader : IUserProfileReader
{
    public Task<UserProfile?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult<UserProfile?>(null);
}
