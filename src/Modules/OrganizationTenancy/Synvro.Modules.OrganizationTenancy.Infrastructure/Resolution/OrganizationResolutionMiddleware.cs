using Microsoft.AspNetCore.Http;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Web;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>The organization of the current request (what <see cref="IOrganizationContext"/> is for handlers).</summary>
internal sealed record ResolvedOrganizationContext(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

/// <summary>
/// First middleware after correlation and error handling (FR-RLM-004). Uses only the real <c>Host</c>: <c>X-Forwarded-Host</c> and <c>Forwarded</c> are never read here, and
/// forwarded-header processing is off unless trusted proxies are configured (AB-01, AS-RLM-09). Unknown host: 421. Organization not <c>Active</c>: 403, without revealing the state.
/// Health and metrics are host-agnostic and bypass resolution.
/// </summary>
public sealed class OrganizationResolutionMiddleware(RequestDelegate next, OrganizationResolver resolver, IEnumerable<IOrganizationResolutionExemption> exemptions)
{
    private static readonly string[] ExemptPrefixes = ["/health/", "/metrics"];

    public async Task InvokeAsync(HttpContext context, IOrganizationContextSetter setter)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(setter);
        if (exemptions.Any(e => e.Exempts(context.Request.Path)) || ExemptPrefixes.Any(p => context.Request.Path.StartsWithSegments(p.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) || context.Request.Path.Value?.StartsWith(p, StringComparison.OrdinalIgnoreCase) == true))
        {
            await next(context);
            return;
        }

        var resolution = await resolver.ResolveAsync(context.Request.Host.Host, context.RequestAborted);
        switch (resolution.Kind)
        {
            case ResolutionKind.Resolved:
                var organization = resolution.Organization!;
                setter.Set(new ResolvedOrganizationContext(new OrganizationId(organization.OrganizationId), organization.Slug, new Uri(organization.Issuer)));
                await next(context);
                return;
            case ResolutionKind.NotServing:
                await ProblemResults.From(Error.Forbidden("organization.unavailable", "This organization is not available.")).ExecuteAsync(context);
                return;
            default:
                context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                await Results.Problem(
                    statusCode: StatusCodes.Status421MisdirectedRequest,
                    title: "This host is not served by this platform.",
                    extensions: new Dictionary<string, object?> { ["code"] = "organization.unknown_host" }).ExecuteAsync(context);
                return;
        }
    }
}
