using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Bearer authentication of the evaluate API (FR-AZ-004, AS-AZ-09). The token is validated by OpenIddict like the admin token (a revoked, expired or foreign one is 401). It must carry
/// the <c>authz.evaluate</c> scope and the <c>synvro-authz</c> audience, which only a client-credentials token of an application gets: anything else is 403. Each calling application has
/// its own limit (<see cref="RequestLimits.EvaluateAsync"/>), refused with 429.
/// </summary>
public static class EvaluateBearer
{
    public const string Scope = "authz.evaluate";

    public const string Audience = "synvro-authz";

    public const string Prefix = "/authz/v1";

    /// <summary>After <see cref="AdminBearer.UseAdminBearer"/> (which gives the request back its path) and <c>UseAuthentication</c>.</summary>
    internal static IApplicationBuilder UseEvaluateBearer(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (http, next) =>
        {
            if (!http.Request.Path.StartsWithSegments(Prefix, StringComparison.Ordinal))
            {
                await next(http);
                return;
            }

            if (!http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                await ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required.")).ExecuteAsync(http);
                return;
            }

            var result = await http.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            if (result.Principal is not { } principal)
            {
                await ProblemResults.From(Error.Unauthorized("auth.invalid_token", "The bearer token is not valid.")).ExecuteAsync(http);
                return;
            }

            if (!principal.HasScope(Scope))
            {
                await ProblemResults.From(Error.Forbidden("authz.scope_required", "The token does not carry the authz.evaluate scope.")).ExecuteAsync(http);
                return;
            }

            if (!principal.HasAudience(Audience) || !Guid.TryParse(principal.GetClaim(AdminBearer.ApplicationClaim), out var application))
            {
                await ProblemResults.From(Error.Forbidden("authz.client_required", "The evaluate API is for applications, acting by client credentials.")).ExecuteAsync(http);
                return;
            }

            var organization = http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current ?? throw new OrganizationContextMissingException();
            var decision = await http.RequestServices.GetRequiredService<RequestLimits>().EvaluateAsync(organization.OrganizationId.Value, application, http.RequestAborted);
            if (!decision.Allowed)
            {
                http.Response.Headers.RetryAfter = RequestLimits.RetryAfterSeconds(decision.RetryAfter);
                await ProblemResults.From(Error.RateLimited("rate_limit.exceeded", "Too many requests. Try again later.")).ExecuteAsync(http);
                return;
            }

            http.RequestServices.GetRequiredService<EvaluateCallerHolder>().ApplicationId = application;
            await next(http);
        });
    }
}

/// <summary>The calling application of the request in progress, set by <see cref="EvaluateBearer"/>.</summary>
internal sealed class EvaluateCallerHolder : IEvaluateCallerAccessor
{
    public Guid? ApplicationId { get; set; }
}
