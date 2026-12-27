using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;

namespace Synvro.Modules.Authorization.Api;

public sealed record PermissionWriteRequest(string? Key, string? Description, Guid? ApplicationId);

/// <summary>The application permission routes of module 013 (FR-AZ-006, <c>contracts/openapi.yaml</c>). A route organization other than the request's is 404.</summary>
internal static class ApplicationPermissionEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        var p = g.MapGroup("/permissions").AddEndpointFilter(async (call, next) =>
        {
            var context = call.HttpContext.RequestServices.GetService(typeof(IOrganizationContextAccessor)) as IOrganizationContextAccessor;
            return Guid.TryParse(call.HttpContext.Request.RouteValues["organizationId"] as string, out var id) && context?.Current?.OrganizationId.Value == id
                ? await next(call)
                : ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
        });

        p.MapGet("", async (ApplicationPermissionQueries queries, CancellationToken ct) =>
        {
            var result = await queries.ListAsync(ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(new PermissionPage(result.Value, null));
        }).Produces<PermissionPage>();

        p.MapPost("", async (Guid organizationId, PermissionWriteRequest? body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
        {
            var key = http.Headers["Idempotency-Key"].ToString() is { Length: > 0 } idem ? idem : null;
            var result = await bus.SendAsync(new CreateApplicationPermissionCommand(body?.Key, body?.Description, body?.ApplicationId, key), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/permissions/{Uri.EscapeDataString(result.Value.Key)}", result.Value);
        }).Produces<ApplicationPermissionDto>(StatusCodes.Status201Created);

        p.MapDelete("/{key}", async (string key, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new DeleteApplicationPermissionCommand(key), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }
}

/// <summary>The list page of permissions: the whole registry (at most 200), so no cursor.</summary>
public sealed record PermissionPage(IReadOnlyList<ApplicationPermissionDto> Items, string? NextCursor);
