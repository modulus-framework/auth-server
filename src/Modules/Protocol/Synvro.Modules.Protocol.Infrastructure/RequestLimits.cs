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
public sealed partial class RequestLimits(SharedRateLimiter limiter, ProtocolOptions options, Microsoft.Extensions.Logging.ILogger<RequestLimits> logger)
{
    internal static readonly RateRule[] Token = [new(60, TimeSpan.FromMinutes(1))];
    internal static readonly RateRule[] Authorization = [new(120, TimeSpan.FromMinutes(1))];
    internal static readonly RateRule[] Admin = [new(600, TimeSpan.FromMinutes(1))];
    internal static readonly RateRule[] Introspection = [new(600, TimeSpan.FromMinutes(1))];
    internal static readonly RateRule[] Evaluate = [new(600, TimeSpan.FromMinutes(1))];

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

    /// <summary>
    /// 600 introspection calls a minute for one confidential client (FR-OID-003, AS-OID-22; owner decision 2026-12-07, spec 007 section 9), wherever they come from. Asked only after the secret was
    /// verified, so nobody who merely knows the client id can use it up. Not shared with the token endpoint's 60, and separate from the limit on failed authentication (AB-10). Without Valkey each
    /// instance allows half, so the allowance across instances varies with their number (as for every limit here).
    /// </summary>
    internal async Task<RateDecision> IntrospectionAsync(Guid organization, string clientId, CancellationToken cancellationToken)
    {
        var client = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientId)));
        var decision = await AcquireAsync("introspection", organization, client, Introspection, cancellationToken);
        if (!decision.Allowed)
        {
            // The client id is of an authenticated client. Never a token, a secret or an address.
            LogIntrospectionRefused(logger, organization, clientId, RetryAfterSeconds(decision.RetryAfter));
        }

        return decision;
    }

    [Microsoft.Extensions.Logging.LoggerMessage(EventId = 30, Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Introspection limit reached for organization {OrganizationId}, client {ClientId}; retry after {RetryAfterSeconds} s")]
    private static partial void LogIntrospectionRefused(Microsoft.Extensions.Logging.ILogger logger, Guid organizationId, string clientId, string retryAfterSeconds);

    internal Task<RateDecision> AuthorizationAsync(Guid organization, string address, CancellationToken cancellationToken) =>
        AcquireAsync("authorize", organization, address, Authorization, cancellationToken);

    /// <summary>The principal is the user or the client application the access token stands for, wherever it calls from.</summary>
    internal Task<RateDecision> AdminAsync(Guid organization, Guid principal, CancellationToken cancellationToken) =>
        AcquireAsync("admin", organization, principal.ToString("N"), Admin, cancellationToken);

    /// <summary>
    /// The organization's own quota on the admin API, all principals together (FR-API-004, AS-API-10; <see cref="ProtocolOptions.AdminOrganizationPerMinute"/>). Asked only after the principal's own
    /// limit let the request through, so one principal that keeps asking over its limit cannot use up what the others have.
    /// </summary>
    /// <summary>600 evaluate calls a minute for one calling application (FR-AZ-004; spec 013 section 9, to be confirmed). Asked after the token was verified and its scope checked.</summary>
    internal Task<RateDecision> EvaluateAsync(Guid organization, Guid application, CancellationToken cancellationToken) =>
        AcquireAsync("evaluate", organization, application.ToString("N"), Evaluate, cancellationToken);

    internal Task<RateDecision> AdminOrganizationAsync(Guid organization, CancellationToken cancellationToken) =>
        AcquireAsync("admin_organization", organization, "all", [new RateRule(options.AdminOrganizationPerMinute, TimeSpan.FromMinutes(1))], cancellationToken);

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
