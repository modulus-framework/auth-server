using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Default until module 008 registers resources (Constitution II): no resource audience, nobody introspects for a resource.</summary>
public sealed class NoResourceDirectory : IResourceDirectory
{
    public Task<IReadOnlyList<string>> AudiencesForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<bool> MayIntrospectAsync(Guid organizationId, string clientId, IReadOnlyCollection<string> audiences, CancellationToken cancellationToken) => Task.FromResult(false);
}
