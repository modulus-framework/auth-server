using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.OidcFederation.Application;

namespace Synvro.Modules.OidcFederation.Api;

/// <summary>
/// Admin API of module 014 (<c>contracts/openapi.yaml</c>). Endpoints contain no logic: authorization, step-up, audit and the unit of work are in the command pipeline. The organization of
/// the route must be the one of the request context, otherwise 404 (AS-RLM-14); the organization is never taken from a body.
/// </summary>
public static class FederationEndpoints
{
    public static IEndpointRouteBuilder MapFederationApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/identity-providers");

        g.MapPost("/", async (Guid organizationId, ProviderInput? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body is null)
            {
                return ProblemResults.From(Error.Validation("request.body_required", "A JSON object is required."));
            }

            var key = http.Headers["Idempotency-Key"].ToString();
            var result = await bus.SendAsync(new CreateProviderCommand(body, key.Length == 0 ? null : key), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/identity-providers/{result.Value.Alias}", result.Value);
        }).Produces<IdentityProviderDto>(StatusCodes.Status201Created);

        g.MapGet("/", async (Guid organizationId, int? limit, string? cursor, IOrganizationContextAccessor ctx, ProviderQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.ListAsync(limit, cursor, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<IdentityProviderPage>();

        g.MapGet("/{alias}", async (Guid organizationId, string alias, HttpResponse response, IOrganizationContextAccessor ctx, ProviderQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : WithEtag(response, await queries.GetAsync(alias, ct))).Produces<IdentityProviderDto>();

        g.MapPatch("/{alias}", async (Guid organizationId, string alias, ProviderInput? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            return body is null
                ? ProblemResults.From(Error.Validation("request.body_required", "A JSON object is required."))
                : WithEtag(http.HttpContext.Response, await bus.SendAsync(new UpdateProviderCommand(alias, IfMatch(http), body), ct));
        }).Produces<IdentityProviderDto>();

        g.MapDelete("/{alias}", async (Guid organizationId, string alias, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DeleteProviderCommand(alias), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        g.MapGet("/{alias}/mappers", async (Guid organizationId, string alias, IOrganizationContextAccessor ctx, ProviderQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.MappersAsync(alias, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<MappersDto>();

        g.MapPut("/{alias}/mappers", async (Guid organizationId, string alias, MappersBody? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new PutMappersCommand(alias, body?.Mappers), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<MappersDto>();

        g.MapPost("/{alias}:discover", async (Guid organizationId, string alias, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DiscoverProviderCommand(alias), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<DiscoverResultDto>();

        var links = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/users/{userId:guid}/linked-accounts");

        links.MapGet("/", async (Guid organizationId, Guid userId, IOrganizationContextAccessor ctx, LinkQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.ListAsync(userId, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<LinkedAccountList>();

        links.MapDelete("/{linkId:guid}", async (Guid organizationId, Guid userId, Guid linkId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new UnlinkAccountCommand(userId, linkId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        return app;
    }

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid organizationId) => ctx.Current?.OrganizationId.Value != organizationId;

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("idp.not_found", "No such identity provider."));

    private static int? IfMatch(HttpRequest http) =>
        int.TryParse(http.Headers.IfMatch.ToString().Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : null;

    private static IResult WithEtag(HttpResponse response, Result<IdentityProviderDto> result)
    {
        if (result.IsFailure)
        {
            return ProblemResults.From(result.Error);
        }

        response.Headers.ETag = $"\"{result.Value.RowVersion.ToString(CultureInfo.InvariantCulture)}\"";
        return Results.Ok(result.Value);
    }
}

/// <summary>The body of <c>PUT .../mappers</c>.</summary>
public sealed record MappersBody(IReadOnlyList<Synvro.Modules.OidcFederation.Domain.ClaimMapperInput>? Mappers);
