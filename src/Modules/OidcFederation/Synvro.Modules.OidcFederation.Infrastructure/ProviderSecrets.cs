using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.Modules.OidcFederation.Application;

namespace Synvro.Modules.OidcFederation.Infrastructure;

/// <summary>Where the OpenBao KV mount is, for the references written to the database.</summary>
public sealed record ProviderSecretMount(string Name);

/// <summary>
/// Client secrets in OpenBao, under the organization's own folder, which the erasure of the organization destroys as a whole (FR-RLM-010). Without a secret store nothing is kept (fail closed).
/// </summary>
public sealed class VaultProviderSecrets(ProviderSecretMount mount, ISecretVault? vault = null) : IProviderSecrets
{
    public const string Key = "client_secret";

    public bool Available => vault is not null;

    public async Task<string> StoreAsync(Guid organizationId, Guid providerId, string secret, CancellationToken cancellationToken)
    {
        var path = Path(organizationId, providerId);
        await Vault.PutAsync(path, new Dictionary<string, string> { [Key] = secret }, cancellationToken);
        return $"bao://{mount.Name}/{path}#{Key}";
    }

    public Task RemoveAsync(Guid organizationId, Guid providerId, CancellationToken cancellationToken) => Vault.DeleteAsync(Path(organizationId, providerId), cancellationToken);

    private ISecretVault Vault => vault ?? throw new InvalidOperationException("No secret store is configured.");

    private static string Path(Guid organizationId, Guid providerId) => $"organizations/{organizationId:D}/identity-providers/{providerId:D}";
}
