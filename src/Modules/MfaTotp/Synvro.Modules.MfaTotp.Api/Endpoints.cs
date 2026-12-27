using Synvro.Modules.MfaTotp.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.MfaTotp.Application;

namespace Synvro.Modules.MfaTotp.Api;

/// <summary>Admin API of module 010: the administrator reset (FR-MFA-004). Needs step-up, is audited, and only reaches users of the request's own organization.</summary>
public static class MfaEndpoints
{
    public static IEndpointRouteBuilder MapMfaAdminApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost("/admin/v1/organizations/{organizationId:guid}/users/{userId:guid}/mfa:reset", async (Guid organizationId, Guid userId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (ctx.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            var result = await bus.SendAsync(new ResetUserMfaCommand(userId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        // FR-MFA-007: who enrolled, removed, reset, failed or used a recovery code, newest first.
        app.MapGet("/admin/v1/organizations/{organizationId:guid}/users/{userId:guid}/mfa-history", async (
            Guid organizationId, Guid userId, int? limit, string? cursor, IOrganizationContextAccessor ctx, MfaHistoryQueries queries, CancellationToken ct) =>
        {
            if (ctx.Current?.OrganizationId.Value != organizationId)
            {
                return ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));
            }

            var result = await queries.ListAsync(userId, limit, cursor, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<MfaHistoryPage>();
        return app;
    }
}
