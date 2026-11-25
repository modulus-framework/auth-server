using Synvro.Bff;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.KeyLifecycle.Infrastructure;

namespace Synvro.Host.Web;

/// <summary>Reads the Console client's secret from OpenBao with the web host's own role, and keeps it in memory until a sign-in is refused. It is never logged.</summary>
internal sealed partial class VaultBffClientSecret(ISecretResolver secrets, OpenBaoOptions openBao, ILogger<VaultBffClientSecret> logger) : IBffClientSecret
{
    private volatile string? _secret;

    public async Task<string?> GetAsync(CancellationToken cancellationToken)
    {
        if (_secret is { } known)
        {
            return known;
        }

        try
        {
            return _secret = await secrets.ResolveAsync($"bao://{openBao.KvMount}/{AdminSignInOptions.SecretPath}#{AdminSignInOptions.SecretKey}", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A 404 here usually means the sign-in client was created before the Console was enabled, so it is public and has no secret.
            LogUnreadable(logger, AdminSignInOptions.SecretPath, ex is HttpRequestException { StatusCode: { } status } ? ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture) : ex.GetType().Name);
            return null;
        }
    }

    public void Forget() => _secret = null;

    [LoggerMessage(EventId = 61, Level = LogLevel.Error, Message = "The Console's client secret cannot be read from the vault at {Path}: {Reason}. If setup ran before the Console was enabled, the sign-in client has no secret.")]
    private static partial void LogUnreadable(ILogger logger, string path, string reason);
}
