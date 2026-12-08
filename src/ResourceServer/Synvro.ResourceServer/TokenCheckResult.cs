using System.Security.Claims;

namespace Synvro.ResourceServer;

/// <summary>Why a token was refused. Answer <c>401</c> with <c>WWW-Authenticate: Bearer error="invalid_token"</c> for every reason but <see cref="IntrospectionUnavailable"/> and <see cref="KeysUnavailable"/>, which are failures on the way to the issuer (<c>503</c>).</summary>
public enum TokenCheckError
{
    /// <summary>Not a signed JWT (also an encrypted one).</summary>
    Malformed,

    /// <summary>Its <c>iss</c> is not in <see cref="ResourceServerOptions.Issuers"/>.</summary>
    UnknownIssuer,

    /// <summary>Its <c>aud</c> does not contain <see cref="ResourceServerOptions.Audience"/>.</summary>
    WrongAudience,

    /// <summary>Not an access token (<c>typ</c> other than <c>at+jwt</c>), for example an ID token.</summary>
    WrongType,

    /// <summary>Past <c>exp</c>, before <c>nbf</c>, or without <c>exp</c>.</summary>
    Expired,

    /// <summary>The signature does not verify with a key of the issuer, also after one refresh for an unknown <c>kid</c>.</summary>
    InvalidSignature,

    /// <summary>The issuer's keys could not be read.</summary>
    KeysUnavailable,

    /// <summary>Introspection said the token is not active, or not for this audience (a sensitive operation).</summary>
    Inactive,

    /// <summary>Introspection timed out, failed, or answered 429 or 5xx: the sensitive operation is refused (fail closed).</summary>
    IntrospectionUnavailable,
}

/// <summary>The outcome of a check: the token's claims, or why it was refused.</summary>
public sealed class TokenCheckResult
{
    private TokenCheckResult(ClaimsPrincipal? principal, TokenCheckError? error)
    {
        Principal = principal;
        Error = error;
    }

    /// <summary>The token may be used.</summary>
    public bool IsValid => Error is null;

    /// <summary>The token's claims, when valid.</summary>
    public ClaimsPrincipal? Principal { get; }

    /// <summary>Why it was refused, when not valid.</summary>
    public TokenCheckError? Error { get; }

    internal static TokenCheckResult Valid(ClaimsPrincipal principal) => new(principal, null);

    internal static TokenCheckResult Refused(TokenCheckError error) => new(null, error);
}
