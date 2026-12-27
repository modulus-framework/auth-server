using System.Net;
using Synvro.BuildingBlocks.Application.Secrets;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.Modules.ManagementApi.Application;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary>Where the OpenBao KV mount is, for the references written to the database.</summary>
public sealed record WebhookSecretMount(string Name);

/// <summary>Signing secrets in OpenBao, under the organization's own folder, which the erasure of the organization destroys as a whole (FR-RLM-010). Without a secret store nothing is kept (fail closed).</summary>
public sealed class VaultWebhookSecrets(WebhookSecretMount mount, ISecretVault? vault = null) : IWebhookSecrets
{
    public const string Key = "signing_secret";

    public bool Available => vault is not null;

    public async Task<string> StoreAsync(Guid organizationId, Guid webhookId, string secret, CancellationToken cancellationToken)
    {
        var path = Path(organizationId, webhookId);
        await Vault.PutAsync(path, new Dictionary<string, string> { [Key] = secret }, cancellationToken);
        return $"bao://{mount.Name}/{path}#{Key}";
    }

    public Task RemoveAsync(Guid organizationId, Guid webhookId, CancellationToken cancellationToken) => Vault.DeleteAsync(Path(organizationId, webhookId), cancellationToken);

    private ISecretVault Vault => vault ?? throw new InvalidOperationException("No secret store is configured.");

    private static string Path(Guid organizationId, Guid webhookId) => $"organizations/{organizationId:D}/webhooks/{webhookId:D}";
}

/// <summary>An address written as an IP must be a public one (AB-16).</summary>
public sealed class PublicWebhookDestinations : IWebhookDestinations
{
    public bool IsAllowed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && (!IPAddress.TryParse(address.IdnHost, out var literal) || SsrfGuard.IsPublic(literal));
}
