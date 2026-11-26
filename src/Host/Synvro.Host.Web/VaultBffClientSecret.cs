using System.Collections.Concurrent;
using Synvro.Bff;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.KeyLifecycle.Infrastructure;

namespace Synvro.Host.Web;

/// <summary>Reads each organization's Console client secret from OpenBao with the web host's own role, and keeps it in memory until a sign-in there is refused. It is never logged.</summary>
internal sealed partial class VaultBffClientSecret(ISecretResolver secrets, OpenBaoOptions openBao, ILogger<VaultBffClientSecret> logger) : IBffClientSecret
{
    private readonly ConcurrentDictionary<Guid, string> _known = new();

    public async Task<string?> GetAsync(BffTenant tenant, CancellationToken cancellationToken)
    {
        if (_known.TryGetValue(tenant.OrganizationId, out var known))
        {
            return known;
        }

        var path = tenant.IsPlatform ? AdminSignInOptions.SecretPath : AdminSignInOptions.TenantSecretPath(tenant.OrganizationId);
        try
        {
            return _known[tenant.OrganizationId] = await secrets.ResolveAsync($"bao://{openBao.KvMount}/{path}#{AdminSignInOptions.SecretKey}", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A 404 here usually means there is no confidential sign-in client: the organization (or first-run setup) is older than the Console.
            LogUnreadable(logger, path, ex is HttpRequestException { StatusCode: { } status } ? ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture) : ex.GetType().Name);
            return null;
        }
    }

    public void Forget(BffTenant tenant) => _known.TryRemove(tenant.OrganizationId, out _);

    [LoggerMessage(EventId = 61, Level = LogLevel.Error, Message = "The Console's client secret cannot be read from the vault at {Path}: {Reason}. An organization created before the Console was enabled has no confidential sign-in client.")]
    private static partial void LogUnreadable(ILogger logger, string path, string reason);
}
