using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Api;

/// <summary>Admin API of module 015 (<c>contracts/openapi.yaml</c>), so far the search and the integrity check. The integrity check names no organization in its route: it is the one of the request. A route
/// organization other than that one is 404 (AS-AUD-09).</summary>
public static class AuditEndpoints
{
    public static IEndpointRouteBuilder MapAuditApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/admin/v1/organizations/{organizationId:guid}/audit-events", async (
            Guid organizationId, string? from, string? to, string? actor, string? target, string? action, string? outcome, string? correlationId, int? limit, string? cursor,
            IOrganizationContextAccessor context, AuditEventQueries queries, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            if (!TryTime(from, out var start) || !TryTime(to, out var end))
            {
                return Invalid("audit.range_invalid", "'from' and 'to' are date-times with an offset, such as 2026-01-31T00:00:00Z.");
            }

            var result = await queries.SearchAsync(new AuditSearchRequest(start, end, actor, target, action, outcome, correlationId, limit, cursor), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<AuditEventPage>();

        app.MapGet("/admin/v1/organizations/{organizationId:guid}/security-events", async (
            Guid organizationId, string? severity, int? limit, string? cursor, IOrganizationContextAccessor context, SecurityEventQueries queries, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            var result = await queries.ListAsync(severity, limit, cursor, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<SecurityEventPage>();

        app.MapPost("/admin/v1/organizations/{organizationId:guid}/audit-events:export", async (
            Guid organizationId, ExportRequest request, IOrganizationContextAccessor context, ICommandBus bus, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            if (!TryTime(request.From, out var start) || !TryTime(request.To, out var end))
            {
                return Invalid("audit.range_invalid", "'from' and 'to' are date-times with an offset, such as 2026-01-31T00:00:00Z.");
            }

            var result = await bus.SendAsync(new RequestAuditExportCommand(start, end, request.Format, request.Filters), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Accepted($"/admin/v1/organizations/{organizationId}/audit-events/exports/{result.Value.JobId}", result.Value);
        }).Produces<ExportJobDto>(StatusCodes.Status202Accepted);

        app.MapGet("/admin/v1/organizations/{organizationId:guid}/audit-events/exports/{jobId:guid}", async (
            Guid organizationId, Guid jobId, IOrganizationContextAccessor context, AuditExportQueries queries, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            var result = await queries.FindAsync(jobId, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<ExportJobDto>();

        app.MapGet("/admin/v1/organizations/{organizationId:guid}/audit-events/exports/{jobId:guid}/content", async (
            Guid organizationId, Guid jobId, IOrganizationContextAccessor context, ICommandBus bus, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            var result = await bus.SendAsync(new DownloadAuditExportCommand(jobId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.File(result.Value.Content, result.Value.ContentType, result.Value.Name);
        }).Produces<byte[]>(StatusCodes.Status200OK, "text/csv", "application/json");

        app.MapGet("/admin/v1/organizations/{organizationId:guid}/retention-policy", async (
            Guid organizationId, IOrganizationContextAccessor context, AuditRetentionQueries queries, HttpContext http, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            var result = await queries.GetAsync(ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Tagged(http, result.Value);
        }).Produces<RetentionPolicyDto>();

        app.MapPut("/admin/v1/organizations/{organizationId:guid}/retention-policy", async (
            Guid organizationId, RetentionRequest request, IOrganizationContextAccessor context, ICommandBus bus, HttpContext http, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            var tag = http.Request.Headers.IfMatch.FirstOrDefault()?.Trim().Trim('"');
            int? version = int.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
            var result = await bus.SendAsync(new ReplaceRetentionPolicyCommand(request.Classes, request.LegalHold, request.LegalHoldReason, version), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Tagged(http, result.Value);
        }).Produces<RetentionPolicyDto>();

        // The colon is part of the name, not a route parameter.
        app.MapPost("/admin/v1/audit:verify", async (string? chain, string? from, string? to, ICommandBus bus, CancellationToken ct) =>
        {
            if (chain is not (null or "organization" or "platform"))
            {
                return Invalid("audit.chain_invalid", "'chain' is 'organization' or 'platform'.");
            }

            if (!TryTime(from, out var start) || !TryTime(to, out var end))
            {
                return Invalid("audit.range_invalid", "'from' and 'to' are date-times with an offset, such as 2026-01-31T00:00:00Z.");
            }

            var result = await bus.SendAsync(new VerifyAuditChainCommand(chain == "platform", start, end), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<VerifyResultDto>();

        return app;
    }

    /// <summary><c>ExportRequest</c> of the contract.</summary>
    public sealed record ExportRequest(string? From, string? To, string? Format, Dictionary<string, string>? Filters);

    private static IResult Tagged(HttpContext http, RetentionPolicyDto policy)
    {
        http.Response.Headers.ETag = $"\"{policy.Version.ToString(CultureInfo.InvariantCulture)}\"";
        return Results.Ok(policy);
    }

    /// <summary><c>RetentionPolicy</c> of the contract, as sent.</summary>
    public sealed record RetentionRequest(List<RetentionClassDto>? Classes, bool? LegalHold, string? LegalHoldReason);

    private static IResult Invalid(string code, string message) => ProblemResults.From(Error.Validation(code, message));

    /// <summary>RFC 3339 as the contract says: the offset is required, so that a time never depends on the server's zone.</summary>
    private static bool TryTime(string? text, out DateTimeOffset? value)
    {
        value = null;
        if (text is null)
        {
            return true;
        }

        string[] formats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];
        var hasOffset = text.EndsWith('Z') || (text.Length > 6 && text[^6] is '+' or '-');
        if (!hasOffset || !DateTimeOffset.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return false;
        }

        value = parsed.ToUniversalTime();
        return true;
    }
}
