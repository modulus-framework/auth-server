using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Default until module 008 registers scopes: no scope is registered, so none names a permission.</summary>
public sealed class NoScopeRequirements : IScopeRequirements
{
    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(new Dictionary<string, IReadOnlyList<string>>());
}
