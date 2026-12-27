using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// <c>/account/v1/sessions</c> (FR-SES-003), for the Account Portal's backend: the caller lists and ends their own sessions, never anyone's else. Ending a session ends its token families
/// and queues the back-channel logouts, as signing out does. The session behind the token cannot be ended here: that is signing out.
/// </summary>
internal static class AccountSessionsApi
{
    public static void MapAccountSessionsApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/account/v1/sessions", (Delegate)List).Produces<ListPage<OwnSessionItem>>().ExcludeFromDescription();
        endpoints.MapDelete("/account/v1/sessions/{sessionId}", (Delegate)EndOne).Produces(StatusCodes.Status204NoContent).ExcludeFromDescription();
        endpoints.MapPost("/account/v1/sessions:revoke-all", (Delegate)EndOthers).Produces(StatusCodes.Status204NoContent).ExcludeFromDescription();
    }

    private static (AccountCaller Caller, Guid Organization)? Caller(HttpContext http, IOrganizationContextAccessor organization) =>
        http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is { } caller && organization.Current is { } current ? (caller, current.OrganizationId.Value) : null;

    private static IResult NoCaller() => ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required."));

    private static async Task<IResult> List(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (Caller(http, organization) is not var (caller, org))
        {
            return NoCaller();
        }

        var sessions = await http.RequestServices.GetRequiredService<IAccountSessions>().ListAsync(org, caller.UserId, caller.SessionId, http.RequestAborted);
        return Results.Ok(new ListPage<OwnSessionItem>(
            [.. sessions.Select(s => new OwnSessionItem(s.Id, s.CreatedAt, s.LastSeenAt, s.IdleExpiresAt, s.AbsoluteExpiresAt, "Active", s.Current))],
            null));
    }

    private static async Task<IResult> EndOne(HttpContext http, IOrganizationContextAccessor organization, string sessionId)
    {
        if (Caller(http, organization) is not var (caller, org))
        {
            return NoCaller();
        }

        if (!Guid.TryParse(sessionId, out var id) || id == Guid.Empty)
        {
            return NotFound();
        }

        if (id == caller.SessionId)
        {
            return ProblemResults.From(Error.Validation("session.current", "This is the session you are in. Sign out to end it."));
        }

        var sessions = http.RequestServices.GetRequiredService<IAccountSessions>();
        if (!await sessions.EndAsync(org, caller.UserId, id, http.RequestAborted))
        {
            return NotFound();
        }

        await http.RequestServices.GetRequiredService<ISessionTokenRevoker>().RevokeForSessionAsync(org, id, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> EndOthers(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (Caller(http, organization) is not var (caller, org))
        {
            return NoCaller();
        }

        var ended = await http.RequestServices.GetRequiredService<IAccountSessions>().EndOthersAsync(org, caller.UserId, caller.SessionId, http.RequestAborted);
        var revoker = http.RequestServices.GetRequiredService<ISessionTokenRevoker>();
        foreach (var id in ended)
        {
            await revoker.RevokeForSessionAsync(org, id, http.RequestAborted);
        }

        return Results.NoContent();
    }

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("session.not_found", "No such session."));
}
