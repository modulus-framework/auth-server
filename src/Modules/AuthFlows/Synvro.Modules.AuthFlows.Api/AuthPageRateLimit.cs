using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Web.RateLimiting;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// The limit on the credential-taking POSTs of the auth pages (login, second step, forgot and reset password, accept invitation, registration; AB-09), for one client address in one
/// organization: a short and a long window, both (owner decision 2026-11-27, spec 009 section 9). A guard against one address trying many accounts; the per-account limits stay in the
/// services. Counted by <see cref="SharedRateLimiter"/>, so shared between instances; the host registers the counter store.
/// </summary>
public static class AuthPageRateLimit
{
    public const string Policy = "auth-pages";

    public const int DefaultPermits = 30;

    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);

    public const int DefaultBurstPermits = 10;

    public static readonly TimeSpan DefaultBurstWindow = TimeSpan.FromMinutes(1);

    /// <summary>Behind a proxy the address is the real client only when trusted forwarded headers are configured (AB-01), otherwise every client shares the proxy's allowance.</summary>
    public static IServiceCollection AddAuthPageRateLimit(this IServiceCollection services, int permits = DefaultPermits, TimeSpan? window = null, int burstPermits = DefaultBurstPermits, TimeSpan? burstWindow = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        RateRule[] rules = [Rule(burstPermits, burstWindow ?? DefaultBurstWindow, "burst"), Rule(permits, window ?? DefaultWindow, "long")];
        services.AddSharedRateLimiting();
        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(Policy, context => context.RequestServices.SharedPartition(
                Policy,
                context.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current?.OrganizationId.Value.ToString() ?? "none",
                (context.Connection.RemoteIpAddress ?? IPAddress.None).ToString(),
                rules));
            options.OnRejected = async (context, token) =>
            {
                var wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var left) ? left : rules[^1].Window;
                context.HttpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                context.HttpContext.Response.ContentType = "application/problem+json";
                await context.HttpContext.Response.WriteAsync("{\"type\":\"about:blank\",\"title\":\"Too many requests.\",\"status\":429,\"code\":\"rate_limited\"}", token);
            };
        });
    }

    private static RateRule Rule(int permits, TimeSpan window, string which) =>
        permits >= 1 && window >= TimeSpan.FromSeconds(1)
            ? new RateRule(permits, window)
            : throw new InvalidOperationException($"The {which} rate limit of the sign-in pages needs at least 1 permit and a window of at least a second (AuthFlows:PageRateLimit).");

    internal static RouteHandlerBuilder Limited(this RouteHandlerBuilder builder) => builder.RequireRateLimiting(Policy);
}
