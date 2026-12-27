using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.ManagementApi.Application;

namespace Synvro.Modules.ManagementApi.Api;

/// <summary>The body of a report request.</summary>
public sealed record ReportBody(string? Type, string? Format, IReadOnlyDictionary<string, string>? Filters);

/// <summary>The body of a webhook create or update.</summary>
public sealed record WebhookBody(string? Url, IReadOnlyList<string>? Events, bool? Enabled);

/// <summary>
/// Admin API of module 016 (<c>contracts/openapi.yaml</c>). Endpoints contain no logic: authorization, step-up, audit and the unit of work are in the command pipeline. The organization of
/// the route must be the one of the request context, otherwise 404 (AS-RLM-14); the organization is never taken from a body.
/// </summary>
public static class ManagementApiEndpoints
{
    public static IEndpointRouteBuilder MapManagementApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapReports();
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/webhooks");

        g.MapPost("/", async (Guid organizationId, WebhookBody? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body is null)
            {
                return BodyRequired();
            }

            var key = http.Headers["Idempotency-Key"].ToString();
            var result = await bus.SendAsync(new CreateWebhookCommand(body.Url, body.Events, body.Enabled, key.Length == 0 ? null : key), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/webhooks/{result.Value.Id}", result.Value);
        }).Produces<WebhookDto>(StatusCodes.Status201Created);

        g.MapGet("/", async (Guid organizationId, int? limit, string? cursor, IOrganizationContextAccessor ctx, WebhookQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.ListAsync(limit, cursor, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<WebhookPage>();

        g.MapGet("/{webhookId:guid}", async (Guid organizationId, Guid webhookId, HttpResponse response, IOrganizationContextAccessor ctx, WebhookQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : WithEtag(response, await queries.GetAsync(webhookId, ct))).Produces<WebhookDto>();

        g.MapPatch("/{webhookId:guid}", async (Guid organizationId, Guid webhookId, WebhookBody? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            return body is null
                ? BodyRequired()
                : WithEtag(http.HttpContext.Response, await bus.SendAsync(new UpdateWebhookCommand(webhookId, IfMatch(http), body.Url, body.Events, body.Enabled), ct));
        }).Produces<WebhookDto>();

        g.MapDelete("/{webhookId:guid}", async (Guid organizationId, Guid webhookId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DeleteWebhookCommand(webhookId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        g.MapPost("/{webhookId:guid}:rotate-secret", async (Guid organizationId, Guid webhookId, HttpResponse response, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : WithEtag(response, await bus.SendAsync(new RotateWebhookSecretCommand(webhookId), ct))).Produces<WebhookDto>();

        g.MapPost("/{webhookId:guid}:test", async (Guid organizationId, Guid webhookId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Answer(await bus.SendAsync(new TestWebhookCommand(webhookId), ct))).Produces<WebhookDeliveryDto>();

        g.MapGet("/{webhookId:guid}/deliveries", async (Guid organizationId, Guid webhookId, int? limit, string? cursor, IOrganizationContextAccessor ctx, WebhookQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.DeliveriesAsync(webhookId, limit, cursor, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<WebhookDeliveryPage>();

        g.MapPost("/{webhookId:guid}/deliveries/{deliveryId:guid}:replay", async (Guid organizationId, Guid webhookId, Guid deliveryId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Answer(await bus.SendAsync(new ReplayWebhookDeliveryCommand(webhookId, deliveryId), ct))).Produces<WebhookDeliveryDto>();

        return app;
    }

    /// <summary>FR-API-007: report jobs. The download gives the file once.</summary>
    private static void MapReports(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/reports");

        g.MapPost("/", async (Guid organizationId, ReportBody? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body is null)
            {
                return BodyRequired();
            }

            var key = http.Headers["Idempotency-Key"].ToString();
            var result = await bus.SendAsync(new RequestReportCommand(body.Type, body.Format, body.Filters, key.Length == 0 ? null : key), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Accepted($"/admin/v1/organizations/{organizationId}/reports/{result.Value.Id}", result.Value);
        }).Produces<ReportDto>(StatusCodes.Status202Accepted);

        g.MapGet("/{reportId:guid}", async (Guid organizationId, Guid reportId, HttpResponse response, IOrganizationContextAccessor ctx, ReportQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.GetAsync(reportId, ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            response.Headers.ETag = $"\"{result.Value.Status}\"";
            return Results.Ok(result.Value);
        }).Produces<ReportDto>();

        g.MapGet("/{reportId:guid}/content", async (Guid organizationId, Guid reportId, HttpResponse response, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DownloadReportCommand(reportId), ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            response.Headers.CacheControl = "no-store";
            return Results.File(result.Value.Content, result.Value.ContentType, result.Value.Name);
        }).Produces<byte[]>(StatusCodes.Status200OK, "text/csv", "application/json");
    }

    private static IResult Answer(Result<WebhookDeliveryDto> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid organizationId) => ctx.Current?.OrganizationId.Value != organizationId;

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("webhook.not_found", "No such webhook."));

    private static IResult BodyRequired() => ProblemResults.From(Error.Validation("request.body_required", "A JSON object is required."));

    private static int? IfMatch(HttpRequest http) =>
        int.TryParse(http.Headers.IfMatch.ToString().Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : null;

    private static IResult WithEtag(HttpResponse response, Result<WebhookDto> result)
    {
        if (result.IsFailure)
        {
            return ProblemResults.From(result.Error);
        }

        response.Headers.ETag = $"\"{result.Value.RowVersion.ToString(CultureInfo.InvariantCulture)}\"";
        return Results.Ok(result.Value);
    }
}
