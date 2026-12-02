namespace Synvro.Bff;

/// <summary>
/// Settings of the Console's backend-for-frontend (<c>Console</c> section). Everything that decides trust comes from configuration, never from request headers: the origin the browser uses,
/// and where the code is exchanged.
/// </summary>
public sealed class BffOptions
{
    public const int KeySize = 32;

    /// <summary>A Console session never outlives this (security baseline: admin sessions at most 8 hours). In practice it ends with the access token.</summary>
    public static readonly TimeSpan MaxSessionLifetime = TimeSpan.FromHours(8);

    private BffOptions(Uri publicOrigin, Uri backchannel, string clientId, byte[] sessionKey)
    {
        PublicOrigin = publicOrigin;
        Backchannel = backchannel;
        ClientId = clientId;
        SessionKey = sessionKey;
    }

    /// <summary>Scheme, host and port the browser uses for the Platform Organization. Its scheme and port are those of every tenant's host too.</summary>
    public Uri PublicOrigin { get; }

    /// <summary>Where the web host reaches its own token endpoint.</summary>
    public Uri Backchannel { get; }

    public string ClientId { get; }

    public byte[] SessionKey { get; }

    /// <summary>
    /// The origin the Console is served at for one organization, or null when it is not served there: the configured one for the Platform Organization; for any other, its registered hostname
    /// (the host of its issuer, which only the platform sets) with the configured port, over https only.
    /// </summary>
    public Uri? OriginFor(bool isPlatform, Uri issuer)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        if (isPlatform)
        {
            return PublicOrigin;
        }

        return PublicOrigin.Scheme == Uri.UriSchemeHttps ? new UriBuilder(Uri.UriSchemeHttps, issuer.Host, PublicOrigin.Port).Uri : null;
    }

    /// <summary>Builds the options or stops the host, naming the setting and never a value (FR-FND-005). Plain http is accepted for a localhost origin only.</summary>
    public static BffOptions Create(string? publicOrigin, string? backchannel, string? sessionKey, string clientId, string section = "Console")
    {
        var origin = Origin_(publicOrigin, section + ":PublicOrigin");
        if (origin.Scheme == Uri.UriSchemeHttp && !IsLocalhost(origin.Host))
        {
            throw new InvalidOperationException($"Setting '{section}:PublicOrigin' must use https (http is accepted for localhost only).");
        }

        var back = string.IsNullOrWhiteSpace(backchannel) ? origin : Origin_(backchannel, section + ":BackchannelAddress");
        if (back.Scheme == Uri.UriSchemeHttp && !back.IsLoopback)
        {
            throw new InvalidOperationException($"Setting '{section}:BackchannelAddress' must use https, or http on a loopback address.");
        }

        var key = new byte[(sessionKey ?? string.Empty).Length];
        if (string.IsNullOrWhiteSpace(sessionKey) || !Convert.TryFromBase64String(sessionKey, key, out var written) || written != KeySize)
        {
            throw new InvalidOperationException($"Setting '{section}:SessionKey' is required: base64 of exactly {KeySize} random bytes.");
        }

        return new BffOptions(origin, back, clientId, key[..KeySize]);
    }

    private static bool IsLocalhost(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    private static Uri Origin_(string? value, string setting) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.PathAndQuery == "/" && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            ? uri
            : throw new InvalidOperationException($"Setting '{setting}' is required: an origin such as https://auth.example.com, without a path.");
}
