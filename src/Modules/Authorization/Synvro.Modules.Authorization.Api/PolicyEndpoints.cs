using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Authorization.Application.Policies;

namespace Synvro.Modules.Authorization.Api;

public sealed record PolicyWriteRequest(string? Key, string? Description);

public sealed record PolicyVersionWriteRequest(JsonElement Definition);

public sealed record PolicyTestRequest(IReadOnlyList<JsonElement>? Fixtures);

/// <summary>The policy routes of module 013 (<c>contracts/openapi.yaml</c>). A route organization other than the request's is 404.</summary>
internal static class PolicyEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        var p = g.MapGroup("/policies").AddEndpointFilter(async (call, next) =>
        {
            var context = call.HttpContext.RequestServices.GetService(typeof(IOrganizationContextAccessor)) as IOrganizationContextAccessor;
            return Guid.TryParse(call.HttpContext.Request.RouteValues["organizationId"] as string, out var id) && context?.Current?.OrganizationId.Value == id
                ? await next(call)
                : ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
        });

        p.MapGet("", async (int? limit, string? cursor, PolicyQueries queries, CancellationToken ct) =>
        {
            var result = await queries.ListAsync(limit, cursor, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<PolicyPage>();

        p.MapGet("/{policyId:guid}", async (Guid policyId, HttpResponse response, PolicyQueries queries, CancellationToken ct) => Tagged(response, await queries.GetAsync(policyId, ct))).Produces<PolicyDto>();

        p.MapPost("", async (Guid organizationId, PolicyWriteRequest? body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new CreatePolicyCommand(body?.Key, body?.Description, IdempotencyKey(http)), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/policies/{result.Value.Id}", result.Value);
        }).Produces<PolicyDto>(StatusCodes.Status201Created);

        p.MapPatch("/{policyId:guid}", async (Guid policyId, PolicyWriteRequest? body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
        {
            var tag = http.Headers.IfMatch.FirstOrDefault()?.Trim().Trim('"');
            int? version = int.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
            return Tagged(http.HttpContext.Response, await bus.SendAsync(new UpdatePolicyCommand(policyId, body?.Key, body?.Description, version), ct));
        }).Produces<PolicyDto>();

        p.MapDelete("/{policyId:guid}", async (Guid policyId, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new DeletePolicyCommand(policyId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        p.MapPost("/{policyId:guid}/versions", async (Guid organizationId, Guid policyId, PolicyVersionWriteRequest? body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
        {
            var definition = body is { Definition.ValueKind: JsonValueKind.Object } ? body.Definition.GetRawText() : null;
            var result = await bus.SendAsync(new CreatePolicyVersionCommand(policyId, definition, IdempotencyKey(http)), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/policies/{policyId}", result.Value);
        }).Produces<PolicyVersionDto>(StatusCodes.Status201Created);

        p.MapPost("/{policyId:guid}/versions/{version:int}:test", async (Guid policyId, int version, PolicyTestRequest? body, ICommandBus bus, CancellationToken ct) =>
            Answer(await bus.SendAsync(new TestPolicyVersionCommand(policyId, version, body?.Fixtures), ct))).Produces<TestResultDto>();

        p.MapPost("/{policyId:guid}/versions/{version:int}:publish", async (Guid policyId, int version, ICommandBus bus, CancellationToken ct) =>
            Answer(await bus.SendAsync(new PublishPolicyVersionCommand(policyId, version), ct))).Produces<PolicyVersionDto>();

        p.MapPost("/{policyId:guid}/versions/{version:int}:rollback", async (Guid policyId, int version, ICommandBus bus, CancellationToken ct) =>
            Answer(await bus.SendAsync(new RollbackPolicyVersionCommand(policyId, version), ct))).Produces<PolicyVersionDto>();
    }

    private static IResult Answer<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    private static IResult Tagged(HttpResponse response, Result<PolicyDto> result)
    {
        if (result.IsSuccess)
        {
            response.Headers.ETag = $"\"{result.Value.RowVersion.ToString(CultureInfo.InvariantCulture)}\"";
        }

        return Answer(result);
    }

    private static string? IdempotencyKey(HttpRequest http) => http.Headers["Idempotency-Key"].ToString() is { Length: > 0 } key ? key : null;
}
