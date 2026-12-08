namespace Synvro.ResourceServer;

/// <summary>How a sensitive operation learns that a still-unexpired access token was ended (FR-OID-010).</summary>
public enum RevocationCheck
{
    /// <summary>No check beyond the signature: a token ended at the server stays usable until <c>exp</c> (at most 10 minutes).</summary>
    None,

    /// <summary>Ask the issuer's introspection endpoint (RFC 7662) with the API's linked confidential client; positive answers are kept at most 30 seconds.</summary>
    Introspect,

    /// <summary>Not built in R1 (owner decision 2026-12-06, option C is an R2 candidate): choosing it fails at configuration.</summary>
    SessionFeed,
}

/// <summary>Configuration of <see cref="ResourceServerTokenValidator"/>.</summary>
public sealed class ResourceServerOptions
{
    /// <summary>The issuers accepted, each exactly as the server's discovery document gives it (for example <c>https://acme.auth.example.com/</c>). A token from any other issuer is refused before any call.</summary>
    public IList<string> Issuers { get; } = [];

    /// <summary>This API's resource identifier, as registered in the Admin API; a token must carry it in <c>aud</c>.</summary>
    public string Audience { get; set; } = "";

    /// <summary>What <see cref="ResourceServerTokenValidator.ValidateSensitiveAsync"/> adds to the signature check.</summary>
    public RevocationCheck RevocationCheck { get; set; } = RevocationCheck.None;

    /// <summary>The confidential client linked to the resource (its introspection client); needed for <see cref="RevocationCheck.Introspect"/>.</summary>
    public string? ClientId { get; set; }

    /// <summary>That client's secret. Keep it out of source control.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Tolerance on <c>exp</c> and <c>nbf</c>. Default 30 seconds.</summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>After this long a sensitive operation whose introspection call has not answered is refused. Default 5 seconds.</summary>
    public TimeSpan IntrospectionTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long the signing keys of an issuer are used before they are read again. Default 10 minutes.</summary>
    public TimeSpan KeySetLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Refuse an issuer, key set or introspection address that is not https. Turn off only in tests.</summary>
    public bool RequireHttps { get; set; } = true;
}
