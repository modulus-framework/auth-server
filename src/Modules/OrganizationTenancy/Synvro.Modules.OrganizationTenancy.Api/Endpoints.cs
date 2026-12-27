using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Application.Config;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Application.Queries;
using Synvro.Modules.OrganizationTenancy.Application.ReservedSlugs;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Api;

/// <summary>
/// Admin API of module 001 (<c>contracts/openapi.yaml</c>). Endpoints contain no logic: they translate HTTP to a command or query and the result to HTTP.
/// Authorization, step-up, idempotency, audit and the unit of work are in the command pipeline. Endpoints scoped to one organization compare the id of the route with the
/// organization of the request context and answer <c>404</c> on a mismatch (AS-RLM-14).
/// </summary>
public static class OrganizationEndpoints
{
    private const int MaxSettingsBytes = 256 * 1024;
    private const int MaxImportBytes = 1024 * 1024;

    public static IEndpointRouteBuilder MapOrganizationTenancyApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/admin/v1");

        g.MapPost("/organizations", async (CreateOrganizationBody body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
        {
            // In the contract but not built: refuse, rather than accept and silently drop (a caller would believe an owner was invited).
            if (body?.UnsupportedField is { } field)
            {
                return ProblemResults.From(Error.Validation("organization.field_not_supported", $"'{field}' is not supported yet."));
            }

            var result = await bus.SendAsync(new CreateOrganizationCommand(body?.Name, body?.Slug, body?.PrimaryHostname, http.Headers["Idempotency-Key"].FirstOrDefault(), body?.OwnerEmail), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Accepted($"/admin/v1/organizations/{result.Value.Id}", result.Value);
        }).Produces<OrganizationDto>(StatusCodes.Status202Accepted);

        g.MapGet("/organizations", async (int? limit, string? cursor, OrganizationQueries q, CancellationToken ct) =>
            Map(await q.ListAsync(limit, cursor, ct))).Produces<Page<OrganizationDto>>();

        g.MapGet("/organizations/{organizationId:guid}", async (Guid organizationId, OrganizationQueries q, CancellationToken ct) =>
        {
            var result = await q.GetAsync(organizationId, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : WithEtag(result.Value.RowVersion, result.Value.Organization);
        }).Produces<OrganizationDto>();

        g.MapPatch("/organizations/{organizationId:guid}", async (Guid organizationId, OrganizationPatch body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new RenameOrganizationCommand(body?.Name, IfMatch(http)), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : WithEtag(result.Value.RowVersion, result.Value.Organization);
        }).Produces<OrganizationDto>();

        // Platform actions like the lifecycle ones: the id names the target organization and the answer carries nothing about its users (FR-RLM-001).
        g.MapPost("/organizations/{organizationId:guid}/owner-invitation:resend", async (Guid organizationId, ICommandBus bus, CancellationToken ct) =>
            Accepted(await bus.SendAsync(new ResendOwnerInvitationCommand(organizationId), ct))).Produces<OwnerInvitationDto>(StatusCodes.Status202Accepted);

        g.MapPut("/organizations/{organizationId:guid}/owner-invitation", async (Guid organizationId, OwnerInvitationReplaceRequest body, ICommandBus bus, CancellationToken ct) =>
            Accepted(await bus.SendAsync(new ReplaceOwnerInvitationCommand(organizationId, body?.OwnerEmail), ct))).Produces<OwnerInvitationDto>(StatusCodes.Status202Accepted);

        MapOwnerRecovery(g);
        MapLegalHold(g);

        MapTransition(g, "suspend", OrganizationAction.Suspend);
        MapTransition(g, "activate", OrganizationAction.Activate);
        MapTransition(g, "archive", OrganizationAction.Archive);
        MapTransition(g, "delete", OrganizationAction.Delete);
        MapTransition(g, "restore", OrganizationAction.Restore);

        g.MapGet("/organizations/{organizationId:guid}/settings", async (Guid organizationId, IOrganizationContextAccessor ctx, OrganizationSettingsReader reader, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await reader.GetAsync(ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : WithEtag(result.Value.RowVersion, result.Value.Settings);
        }).Produces<OrganizationSettingsDto>();

        g.MapPut("/organizations/{organizationId:guid}/settings", async (Guid organizationId, OrganizationSettingsDto body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new UpdateOrganizationSettingsCommand(body, IfMatch(http)), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : WithEtag(result.Value.RowVersion, result.Value.Settings);
        }).Produces<OrganizationSettingsDto>().WithMetadata(new RequestSizeLimitAttribute(MaxSettingsBytes));

        g.MapPost("/organizations:validate-hostname", async (HostnameCheck body, OrganizationQueries q, CancellationToken ct) =>
            Map(await q.ValidateHostnameAsync(body?.Hostname, ct))).Produces<HostnameCheckResult>();

        g.MapPost("/organizations/{organizationId:guid}/config:export", async (Guid organizationId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            return Map(await bus.SendAsync(new ExportOrganizationConfigCommand(), ct));
        }).Produces<ConfigDocumentDto>();

        g.MapPost("/organizations:import", async (ImportRequest body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
            Map(await bus.SendAsync(new ImportOrganizationConfigCommand(body?.Document, body?.DryRun ?? true, http.Headers["Idempotency-Key"].FirstOrDefault(), body?.OwnerEmail), ct))).Produces<ImportResult>()
            .WithMetadata(new RequestSizeLimitAttribute(MaxImportBytes));

        g.MapGet("/reserved-slugs", async (HttpResponse response, ReservedSlugReader reader, CancellationToken ct) =>
        {
            var result = await reader.ListAsync(ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : ReservedList(response, result.Value);
        }).Produces<Page<ReservedSlugDto>>();

        g.MapPut("/reserved-slugs", async (List<ReservedSlugDto> body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new ReplaceReservedSlugsCommand(body, http.Headers.IfMatch.FirstOrDefault()), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : ReservedList(http.HttpContext.Response, result.Value);
        }).Produces<Page<ReservedSlugDto>>();

        return app;
    }

    /// <summary>FR-RLM-011: platform actions on a target organization.</summary>
    private static void MapLegalHold(RouteGroupBuilder g)
    {
        g.MapGet("/organizations/{organizationId:guid}/legal-hold", async (Guid organizationId, LegalHoldQueries q, CancellationToken ct) =>
            Map(await q.GetAsync(organizationId, ct))).Produces<LegalHoldDto>();

        g.MapPut("/organizations/{organizationId:guid}/legal-hold", async (Guid organizationId, LegalHoldBody body, ICommandBus bus, CancellationToken ct) =>
            Map(await bus.SendAsync(new SetLegalHoldCommand(organizationId, body?.Reason), ct))).Produces<LegalHoldDto>();

        g.MapPost("/organizations/{organizationId:guid}/legal-hold:release", async (Guid organizationId, LegalHoldBody body, ICommandBus bus, CancellationToken ct) =>
            Map(await bus.SendAsync(new ReleaseLegalHoldCommand(organizationId, body?.Reason), ct))).Produces<LegalHoldDto>();
    }

    /// <summary>FR-RLM-009. The first three are platform actions on a target organization; the last two belong to the organization of the request.</summary>
    private static void MapOwnerRecovery(RouteGroupBuilder g)
    {
        g.MapGet("/organizations/{organizationId:guid}/owner-recoveries", async (Guid organizationId, OwnerRecoveryQueries q, CancellationToken ct) =>
            Map(await q.ListAsync(organizationId, ct))).Produces<OwnerRecoveryListDto>();

        g.MapPost("/organizations/{organizationId:guid}/owner-recoveries", async (Guid organizationId, OwnerRecoveryRequestBody body, HttpRequest http, ICommandBus bus, OwnerRecoveryQueries q, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new RequestOwnerRecoveryCommand(organizationId, body?.OwnerEmail, body?.Reason, body?.TicketReference, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : await RecoveryAsync(q, organizationId, result.Value.Id, StatusCodes.Status201Created, ct);
        }).Produces<OwnerRecoveryDto>(StatusCodes.Status201Created);

        g.MapPost("/organizations/{organizationId:guid}/owner-recoveries/{recoveryId:guid}:approve", async (Guid organizationId, Guid recoveryId, ICommandBus bus, OwnerRecoveryQueries q, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new ApproveOwnerRecoveryCommand(organizationId, recoveryId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : await RecoveryAsync(q, organizationId, recoveryId, StatusCodes.Status200OK, ct);
        }).Produces<OwnerRecoveryDto>();

        g.MapGet("/organizations/{organizationId:guid}/owner-recovery", async (Guid organizationId, IOrganizationContextAccessor ctx, OwnerRecoveryQueries q, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await q.GetOpenAsync(ct))).Produces<OwnerRecoveryNoticeDto>();

        g.MapPost("/organizations/{organizationId:guid}/owner-recovery/{recoveryId:guid}:cancel", async (Guid organizationId, Guid recoveryId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new CancelOwnerRecoveryCommand(recoveryId), ct))).Produces<OwnerRecoveryNoticeDto>();
    }

    // The commands return only the id (the address stays out of the idempotency store), so the answer is read afterwards, with the read permission checked again.
    private static async Task<IResult> RecoveryAsync(OwnerRecoveryQueries q, Guid organizationId, Guid recoveryId, int status, CancellationToken ct)
    {
        var listed = await q.ListAsync(organizationId, ct);
        return listed.IsFailure ? ProblemResults.From(listed.Error) : Results.Json(listed.Value.Items.Single(r => r.Id == recoveryId), statusCode: status);
    }

    private static void MapTransition(RouteGroupBuilder g, string verb, OrganizationAction action) =>
        g.MapPost($"/organizations/{{organizationId:guid}}:{verb}", async (Guid organizationId, TransitionRequest body, ICommandBus bus, CancellationToken ct) =>
            Map(await bus.SendAsync(new TransitionOrganizationCommand(organizationId, action, body?.Reason), ct))).Produces<OrganizationDto>();

    private static IResult ReservedList(HttpResponse response, IReadOnlyList<ReservedSlugDto> slugs)
    {
        response.Headers.ETag = ContentVersion.Of(ReservedSlugVersion.Entries(slugs));
        return Results.Ok(new Page<ReservedSlugDto>(slugs, null));
    }

    private static IResult Map<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    private static IResult Accepted<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Json(result.Value, statusCode: StatusCodes.Status202Accepted);

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid routeId) => ctx.Current?.OrganizationId.Value != routeId;

#pragma warning disable CA1859 // handlers return IResult from several branches, so the helper must be typed IResult
    private static IResult WithEtag<T>(int rowVersion, T body) => new EtagResult<T>(rowVersion, body);
#pragma warning restore CA1859

    /// <summary>Parses <c>If-Match</c> (<c>"3"</c> or <c>W/"3"</c>); a missing or malformed value gives null, which the commands refuse.</summary>
    internal static int? IfMatch(HttpRequest http)
    {
        var raw = http.Headers.IfMatch.FirstOrDefault()?.Trim();
        if (raw is null)
        {
            return null;
        }

        raw = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
        return int.TryParse(raw.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private sealed class EtagResult<T>(int rowVersion, T body) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = $"\"{rowVersion.ToString(CultureInfo.InvariantCulture)}\"";
            await Results.Ok(body).ExecuteAsync(httpContext);
        }
    }
}

public sealed record HostnameCheck(string? Hostname);

public sealed record OwnerRecoveryRequestBody(string? OwnerEmail, string? Reason, string? TicketReference);

public sealed record LegalHoldBody(string? Reason);

public sealed record ImportRequest(ConfigDocumentDto? Document, bool DryRun = true, string? OwnerEmail = null);

/// <summary>The create request as it arrives: <see cref="CreateOrganizationRequest"/> plus the contract fields that are not built yet, bound only so that they can be refused.</summary>
internal sealed record CreateOrganizationBody(string? Name, string? Slug, string? PrimaryHostname, System.Text.Json.JsonElement? Template, string? OwnerEmail)
{
    public string? UnsupportedField => Template is not null ? "template" : null;
}
