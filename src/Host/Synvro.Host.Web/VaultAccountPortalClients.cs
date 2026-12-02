using System.Collections.Concurrent;
using Synvro.Bff;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.KeyLifecycle.Infrastructure;

namespace Synvro.Host.Web;

/// <summary>
/// Reads each organization's Account Portal client from OpenBao with the web host's own role (spec 018 section 7, proposal D5; the web policy reads <c>organizations/+/account-portal-client</c> since 2026-12-02), and keeps
/// it in memory until a sign-in there is refused. The secret is never logged, returned by an API or put in front-end configuration.
/// </summary>
internal sealed partial class VaultAccountPortalClients(ISecretResolver secrets, OpenBaoOptions openBao, ILogger<VaultAccountPortalClients> logger) : IAccountPortalClients
{
    private readonly ConcurrentDictionary<Guid, BffClientCredentials> _known = new();

    public async Task<BffClientCredentials?> GetAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        if (_known.TryGetValue(organizationId, out var known))
        {
            return known;
        }

        var path = $"organizations/{organizationId}/account-portal-client";
        try
        {
            var id = await secrets.ResolveAsync($"bao://{openBao.KvMount}/{path}#client_id", cancellationToken);
            var secret = await secrets.ResolveAsync($"bao://{openBao.KvMount}/{path}#client_secret", cancellationToken);
            return string.IsNullOrEmpty(id) || string.IsNullOrEmpty(secret) ? null : _known[organizationId] = new BffClientCredentials(id, secret);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogUnreadable(logger, path, ex is HttpRequestException { StatusCode: { } status } ? ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture) : ex.GetType().Name);
            return null;
        }
    }

    public void Forget(Guid organizationId) => _known.TryRemove(organizationId, out _);

    [LoggerMessage(EventId = 62, Level = LogLevel.Error, Message = "The Account Portal's client cannot be read from the vault at {Path}: {Reason}.")]
    private static partial void LogUnreadable(ILogger logger, string path, string reason);
}
