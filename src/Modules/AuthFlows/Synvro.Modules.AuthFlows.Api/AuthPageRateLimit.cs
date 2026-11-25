using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>Per-client-address limit on the credential-taking POSTs of the auth pages (login, forgot and reset password, accept invitation; AB-09). A guard against one address trying many accounts; the per-account limits stay in the services.</summary>
public static class AuthPageRateLimit
{
    public const string Policy = "auth-pages";

    public const int DefaultPermits = 30;

    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Fixed window per remote address, held in memory: it is per instance and resets on restart. A shared (Valkey) limit across instances is the follow-up; behind a proxy the address is the real client
    /// only when trusted forwarded headers are configured (AB-01), otherwise every client shares the proxy's bucket.
    /// </summary>
    public static IServiceCollection AddAuthPageRateLimit(this IServiceCollection services, int permits = DefaultPermits, TimeSpan? window = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var span = window ?? DefaultWindow;
        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(Policy, context => RateLimitPartition.GetFixedWindowLimiter(
                (context.Connection.RemoteIpAddress ?? IPAddress.None).ToString(),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = span, QueueLimit = 0, AutoReplenishment = true }));
            options.OnRejected = async (context, token) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(span.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                context.HttpContext.Response.ContentType = "application/problem+json";
                await context.HttpContext.Response.WriteAsync("{\"type\":\"about:blank\",\"title\":\"Too many requests.\",\"status\":429,\"code\":\"rate_limited\"}", token);
            };
        });
    }

    internal static RouteHandlerBuilder Limited(this RouteHandlerBuilder builder) => builder.RequireRateLimiting(Policy);
}
