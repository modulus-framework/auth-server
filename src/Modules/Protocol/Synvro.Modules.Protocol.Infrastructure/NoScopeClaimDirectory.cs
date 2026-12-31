using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Default until module 008 registers scopes (Constitution II): no scope adds a claim.</summary>
public sealed class NoScopeClaimDirectory : IScopeClaimDirectory
{
    public Task<IReadOnlyList<MappedClaim>> ForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MappedClaim>>([]);
}
