using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Consent.Application;
using Synvro.Modules.Consent.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Consent.Api;

/// <summary>Admin API of module 012 (<c>contracts/openapi.yaml</c>). A route organization other than the one of the request is 404.</summary>
public static class ConsentAdminEndpoints
{
    public static IEndpointRouteBuilder MapConsentAdminApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/admin/v1/organizations/{organizationId:guid}/consents", async (
            Guid organizationId, Guid? userId, Guid? appId, int? limit, string? cursor, IOrganizationContextAccessor context, ConsentAdminQueries queries, HttpContext http, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return NoOrganization();
            }

            var result = await queries.ListAsync(userId, appId, limit, cursor, ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            var (items, next) = result.Value;
            var names = await NamesAsync(http, [.. items.Select(i => i.ApplicationId)], ct);
            return Results.Ok(new ConsentPageDto(
                [.. items.Select(i => new ConsentDto(i.Id, i.UserId, i.ApplicationId, names.GetValueOrDefault(i.ApplicationId) ?? "Unknown application", i.Scopes, i.GrantedAt, i.ExpiresAt))], next));
        }).Produces<ConsentPageDto>();

        app.MapDelete("/admin/v1/organizations/{organizationId:guid}/consents/{consentId:guid}", async (
            Guid organizationId, Guid consentId, IOrganizationContextAccessor context, ICommandBus bus, HttpContext http, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return NoOrganization();
            }

            var result = await bus.SendAsync(new RevokeConsentCommand(consentId), ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            // After the consent is gone: should this fail, no refresh succeeds any more, and the call can be repeated.
            await http.RequestServices.GetRequiredService<IUserApplicationTokenRevoker>()
                .RevokeForUserAndApplicationAsync(organizationId, result.Value.UserId, result.Value.ApplicationId, ct);
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        app.MapGet("/admin/v1/organizations/{organizationId:guid}/reports/consent", async (
            Guid organizationId, string? groupBy, IOrganizationContextAccessor context, ICommandBus bus, HttpContext http, CancellationToken ct) =>
        {
            if (context.Current?.OrganizationId.Value != organizationId)
            {
                return NoOrganization();
            }

            var result = await bus.SendAsync(new ConsentReportCommand(groupBy), ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            var report = result.Value;
            var names = report.ByUser ? new Dictionary<Guid, string>() : await NamesAsync(http, [.. report.Counts.Select(c => c.Id)], ct);
            return Results.Ok(new ConsentReportDto(
                report.ByUser ? "user" : "application", [.. report.Counts.Select(c => new ConsentReportItemDto(c.Id, names.GetValueOrDefault(c.Id), c.Count))], report.Truncated, report.GeneratedAt));
        }).Produces<ConsentReportDto>();

        return app;
    }

    private static IResult NoOrganization() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static Task<IReadOnlyDictionary<Guid, string>> NamesAsync(HttpContext http, IReadOnlyCollection<Guid> applications, CancellationToken cancellationToken) =>
        http.RequestServices.GetRequiredService<IApplicationNames>().NamesAsync(applications, cancellationToken);
}
