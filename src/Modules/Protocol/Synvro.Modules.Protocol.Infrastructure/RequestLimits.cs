using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using OpenIddict.Server;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Web.RateLimiting;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// The request limits of the security baseline at the token and authorization endpoints and on the admin API (FR-API-004; owner decision 2026-11-28, spec 007 section 9). Every request that
/// reaches one counts, whatever becomes of it. Per organization; counted by <see cref="SharedRateLimiter"/>, so shared between instances, and half per instance without Valkey. A refused
/// request is not audited, so a flood cannot grow the audit chain; it is counted in a metric, by limit and organization.
/// </summary>
public sealed class RequestLimits(SharedRateLimiter limiter)
{
    internal static readonly RateRule[] Token = [new(60, TimeSpan.FromMinutes(1))];
    internal static readonly RateRule[] Authorization = [new(120, TimeSpan.FromMinutes(1))];
    internal static readonly RateRule[] Admin = [new(600, TimeSpan.FromMinutes(1))];

    private static readonly Meter Meter = new("Synvro.Protocol");
    private static readonly Counter<long> Refused = Meter.CreateCounter<long>("synvro.rate_limit.refused.total", description: "Requests refused by a request limit, by limit and organization");

    /// <summary>
    /// A confidential client has one allowance, so this must be asked only after its secret was verified: client ids are not secret, and anyone could otherwise use it up. A public client
    /// proves nothing about itself, so it has an allowance for each address (<paramref name="address"/> not null).
    /// </summary>
    internal Task<RateDecision> TokenAsync(Guid organization, string clientId, string? address, CancellationToken cancellationToken)
    {
        var client = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientId)));
        return AcquireAsync("token", organization, address is null ? client : $"{client}:{address}", Token, cancellationToken);
    }

    internal Task<RateDecision> AuthorizationAsync(Guid organization, string address, CancellationToken cancellationToken) =>
        AcquireAsync("authorize", organization, address, Authorization, cancellationToken);

    /// <summary>The principal is the user or the client application the access token stands for, wherever it calls from.</summary>
    internal Task<RateDecision> AdminAsync(Guid organization, Guid principal, CancellationToken cancellationToken) =>
        AcquireAsync("admin", organization, principal.ToString("N"), Admin, cancellationToken);

    private async Task<RateDecision> AcquireAsync(string limit, Guid organization, string who, RateRule[] rules, CancellationToken cancellationToken)
    {
        var decision = await limiter.AcquireAsync($"r:{organization}:rl:{limit}:{who}", rules, cancellationToken);
        if (!decision.Allowed)
        {
            Refused.Add(1, new KeyValuePair<string, object?>("limit", limit), new KeyValuePair<string, object?>("organization", organization.ToString()));
        }

        return decision;
    }

    internal static string AddressOf(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    internal static string RetryAfterSeconds(TimeSpan wait) => Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

    /// <summary>Refuses a protocol request with 429 and <c>Retry-After</c>. OpenIddict picks the status from the OAuth error, so the status is set as the response starts.</summary>
    internal static void Refuse(BaseValidatingContext context, HttpContext http, TimeSpan wait, string description)
    {
        var seconds = RetryAfterSeconds(wait);
        http.Response.OnStarting(() =>
        {
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            http.Response.Headers.RetryAfter = seconds;
            return Task.CompletedTask;
        });
        context.Reject(Errors.TemporarilyUnavailable, description);
    }
}

/// <summary>
/// 120 authorization requests a minute for one address, valid or not (AS-OID-17). Asked before anything looks at the request, so a refused one is never redirected: its redirect URI has not
/// been checked.
/// </summary>
public sealed class LimitAuthorizationRequests(IOrganizationContextAccessor context, RequestLimits limits) : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public async ValueTask HandleAsync(ValidateAuthorizationRequestContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var http = handlerContext.Transaction.GetHttpRequest()?.HttpContext ?? throw new InvalidOperationException("No HTTP request to limit.");
        var decision = await limits.AuthorizationAsync(organization, RequestLimits.AddressOf(http), handlerContext.CancellationToken);
        if (!decision.Allowed)
        {
            RequestLimits.Refuse(handlerContext, http, decision.RetryAfter, "Too many authorization requests. Try again later.");
        }
    }
}
