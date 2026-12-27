using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Authorization.Application.Decisions;

namespace Synvro.Modules.Authorization.Api;

/// <summary>
/// The evaluate API (FR-AZ-004, <c>contracts/openapi.yaml</c>): <c>POST /authz/v1/decisions:evaluate</c>, called by a resource server with an <c>authz.evaluate</c> token (checked by the
/// Protocol module's evaluate bearer), and the decision log of the organization under the admin API (<c>decision.read</c>).
/// </summary>
internal static class DecisionEndpoints
{
    public static void MapEvaluate(IEndpointRouteBuilder app) =>
        app.MapPost("/authz/v1/decisions:evaluate", async (JsonElement body, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new EvaluateDecisionCommand(body), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<EvaluationDto>();

    /// <summary>A route organization other than the request's is 404, as on every admin route (AS-RLM-14).</summary>
    public static void MapLog(RouteGroupBuilder g) =>
        g.MapGet("/decisions", async (int? limit, string? cursor, DecisionQueries queries, CancellationToken ct) =>
        {
            var result = await queries.ListAsync(limit, cursor, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<DecisionPage>().AddEndpointFilter(async (call, next) =>
        {
            var context = call.HttpContext.RequestServices.GetService(typeof(IOrganizationContextAccessor)) as IOrganizationContextAccessor;
            return Guid.TryParse(call.HttpContext.Request.RouteValues["organizationId"] as string, out var id) && context?.Current?.OrganizationId.Value == id
                ? await next(call)
                : ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
        });
}
