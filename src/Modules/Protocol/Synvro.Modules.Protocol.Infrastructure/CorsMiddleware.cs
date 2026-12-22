using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// CORS for the endpoints a browser application calls with script (FR-APP-003, AS-APP-06, gap G-47): discovery, keys, token, userinfo and revocation. An origin is allowed when an active
/// application of the organization lists it (a preflight carries no client, so the applications are asked together, as in Keycloak). The answer names that one origin, never <c>*</c>, allows
/// no credentials and only the methods and headers the endpoint takes. An origin nobody lists gets no CORS header at all, and neither does a lookup that failed (fail closed). Introspection,
/// authorization, logout and the admin API are not here: they are not called by script from another origin.
/// </summary>
public sealed partial class CorsMiddleware(RequestDelegate next, ILogger<CorsMiddleware> logger)
{
    private const string Preflight = "OPTIONS";

    /// <summary>The methods each endpoint takes, which are the only ones a preflight may ask for.</summary>
    private static readonly Dictionary<string, string[]> Endpoints = new(StringComparer.Ordinal)
    {
        ["/.well-known/openid-configuration"] = ["GET"],
        ["/connect/jwks"] = ["GET"],
        ["/connect/token"] = ["POST"],
        ["/connect/userinfo"] = ["GET", "POST"],
        ["/connect/revoke"] = ["POST"],
    };

    /// <summary>What a script may send: the bearer token of userinfo and the form content type of the others.</summary>
    private static readonly HashSet<string> AllowedHeaders = new(StringComparer.OrdinalIgnoreCase) { "authorization", "content-type" };

    public async Task InvokeAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var path = http.Request.Path.Value ?? string.Empty;
        if (!Endpoints.TryGetValue(path.Length > 1 ? path.TrimEnd('/') : path, out var methods)
            || !http.Request.Headers.TryGetValue("Origin", out var origins) || origins.Count != 1 || origins[0] is not { Length: > 0 } origin)
        {
            await next(http);
            return;
        }

        // The answer depends on the Origin, so a shared cache must not reuse it for another origin, allowed or not.
        http.Response.Headers.Append("Vary", "Origin");
        if (!await AllowedAsync(http, origin))
        {
            await next(http);
            return;
        }

        var isPreflight = string.Equals(http.Request.Method, Preflight, StringComparison.Ordinal) && http.Request.Headers.ContainsKey("Access-Control-Request-Method");
        if (!isPreflight)
        {
            http.Response.Headers["Access-Control-Allow-Origin"] = origin;
            await next(http);
            return;
        }

        var wanted = http.Request.Headers["Access-Control-Request-Method"].ToString();
        var requestedHeaders = http.Request.Headers["Access-Control-Request-Headers"].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!methods.Contains(wanted, StringComparer.Ordinal) || requestedHeaders.Any(h => !AllowedHeaders.Contains(h)))
        {
            // Not approved: the browser sees no Access-Control-Allow-Origin and refuses the real request.
            http.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
        http.Response.Headers["Access-Control-Allow-Origin"] = origin;
        http.Response.Headers["Access-Control-Allow-Methods"] = string.Join(", ", methods);
        if (requestedHeaders.Length > 0)
        {
            http.Response.Headers["Access-Control-Allow-Headers"] = string.Join(", ", requestedHeaders);
        }

        http.Response.Headers["Access-Control-Max-Age"] = "600";
    }

    private async Task<bool> AllowedAsync(HttpContext http, string origin)
    {
        // An origin that is not in the canonical form cannot be listed, so the database is not asked.
        if (OriginText.Invalid(origin) || http.RequestServices.GetService(typeof(IOrganizationContextAccessor)) is not IOrganizationContextAccessor { Current: { } current }
            || http.RequestServices.GetService(typeof(IProtocolClientDirectory)) is not IProtocolClientDirectory directory)
        {
            return false;
        }

        try
        {
            return await directory.IsOriginAllowedAsync(current.OrganizationId.Value, origin, http.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogLookupFailed(logger, ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(EventId = 33, Level = LogLevel.Warning, Message = "The CORS origin lookup failed: {ErrorType}")]
    private static partial void LogLookupFailed(ILogger logger, string errorType);
}

/// <summary>A cheap shape check before the database is asked: a scheme and a host, nothing else, in the form a browser sends.</summary>
internal static class OriginText
{
    public static bool Invalid(string origin) =>
        origin.Length > 200 || origin.Contains('*', StringComparison.Ordinal)
        || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        || !string.Equals(origin, uri.Scheme + "://" + uri.Authority, StringComparison.Ordinal);
}
