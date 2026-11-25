using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Deny-all default (Constitution II): used until module 008 registers the real directory.</summary>
public sealed class DenyAllClientDirectory : IProtocolClientDirectory
{
    public Task<ProtocolClient?> AuthenticateAsync(Guid organizationId, string clientId, string? clientSecret, CancellationToken cancellationToken) => Task.FromResult<ProtocolClient?>(null);

    public Task<ProtocolApplication?> FindAsync(Guid organizationId, string clientId, CancellationToken cancellationToken) => Task.FromResult<ProtocolApplication?>(null);
}
