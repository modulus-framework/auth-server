using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Api;

/// <summary>
/// Admin API of module 003 (<c>contracts/openapi.yaml</c>). Endpoints contain no logic: authorization, audit and the unit of work are in the command pipeline. The organization of the route
/// must be the one of the request context, otherwise 404 (AS-RLM-14); the organization is never taken from a body. There is no retry endpoint: see <c>open-questions.md</c>.
/// </summary>
public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationsApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}");

        g.MapGet("/notifications/email", async (Guid organizationId, IOrganizationContextAccessor ctx, NotificationAdminQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Etag(await queries.GetEmailSettingsAsync(ct))).Produces<EmailSettingsDto>();

        g.MapPut("/notifications/email", async (Guid organizationId, SmtpSettingsRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body is null)
            {
                return ProblemResults.From(Error.Validation("notification.settings_invalid", "A body is required."));
            }

            var settings = new EmailSettingsDto(body.Host ?? string.Empty, body.Port ?? 0, body.Security ?? string.Empty, body.Username, body.PasswordRef, body.FromAddress ?? string.Empty, body.FromName, body.Enabled ?? true);
            return Etag(await bus.SendAsync(new PutEmailSettingsCommand(settings, IfMatch(http)), ct));
        }).Produces<EmailSettingsDto>();

        g.MapGet("/notifications/deliveries", async (Guid organizationId, string? status, int? limit, string? cursor, IOrganizationContextAccessor ctx, NotificationAdminQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListDeliveriesAsync(status, limit, cursor, ct))).Produces<DeliveryPage>();

        g.MapGet("/templates/{key}/{locale}", async (Guid organizationId, string key, string locale, HttpResponse response, IOrganizationContextAccessor ctx, NotificationAdminQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Versioned(response, await queries.GetTemplateAsync(key, locale, ct))).Produces<TemplateDto>();

        g.MapPut("/templates/{key}/{locale}", async (Guid organizationId, string key, string locale, TemplateWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            return body?.Subject is null || body.BodyHtml is null
                ? ProblemResults.From(Error.Validation("notification.template_invalid", "Subject and bodyHtml are required."))
                : Versioned(http.HttpContext.Response, await bus.SendAsync(new PutTemplateCommand(key, locale, new TemplateContent(body.Subject, body.BodyHtml, body.BodyText), IfMatch(http)), ct));
        }).Produces<TemplateDto>();

        g.MapPost("/templates/{key}/{locale}:preview", async (Guid organizationId, string key, string locale, TemplateWriteRequest? body, IOrganizationContextAccessor ctx, NotificationAdminQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            return body?.Subject is null || body.BodyHtml is null
                ? ProblemResults.From(Error.Validation("notification.template_invalid", "Subject and bodyHtml are required."))
                : Map(await queries.PreviewAsync(key, new TemplateContent(body.Subject, body.BodyHtml, body.BodyText), ct));
        }).Produces<TemplatePreview>();

        return app;
    }

    private static IResult Etag(Result<EmailSettingsDto> result) => result.IsFailure ? ProblemResults.From(result.Error) : new EtagResult(result.Value);

    private sealed class EtagResult(EmailSettingsDto body) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = $"\"{body.RowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"";
            await Results.Ok(body with { RowVersion = 0 }).ExecuteAsync(httpContext);
        }
    }

    private static IResult Versioned(HttpResponse response, Result<TemplateDto> result)
    {
        if (result.IsSuccess)
        {
            response.Headers.ETag = $"\"{result.Value.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"";
        }

        return Map(result);
    }

    private static int? IfMatch(HttpRequest http)
    {
        var raw = http.Headers.IfMatch.FirstOrDefault()?.Trim();
        if (raw is null)
        {
            return null;
        }

        raw = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
        return int.TryParse(raw.Trim('"'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static IResult Map<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid routeId) => ctx.Current?.OrganizationId.Value != routeId;
}

/// <summary>Body of <c>putEmailSettings</c> (<c>SmtpSettings</c>); <c>passwordRef</c> is a secret reference, never a password.</summary>
public sealed record SmtpSettingsRequest(string? Host, int? Port, string? Security, string? Username, string? PasswordRef, string? FromAddress, string? FromName, bool? Enabled);

/// <summary>Body of <c>putTemplate</c> and <c>previewTemplate</c>.</summary>
public sealed record TemplateWriteRequest(string? Subject, string? BodyHtml, string? BodyText);
