using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// FR-ORG-002, AS-ORG-03: the page of a unit invitation. The link alone does nothing: its holder signs in through the normal login and confirms. A link that is wrong, used, expired or
/// for another address gives one generic page.
/// </summary>
public static class UnitInvitationEndpoints
{
    public const string Path = "/auth/accept-unit-invitation";

    public static IEndpointRouteBuilder MapUnitInvitationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet(Path, Show).ExcludeFromDescription().Limited();
        endpoints.MapPost(Path, Submit).ExcludeFromDescription().DisableAntiforgery().Limited();
        return endpoints;
    }

    private static async Task<IResult> Show(HttpContext http, IOrganizationContextAccessor organization, [FromServices] IUnitInvitationPort invitations, [FromServices] ISessionService sessions, string? token)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!OwnerRecoveryEndpoints.IsToken(token))
        {
            return Results.BadRequest();
        }

        if (await sessions.ValidateAsync(current.OrganizationId.Value, http.Request.Cookies[SessionCookies.Name], http.RequestAborted) is not { } session)
        {
            return Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(Path + "?token=" + token));
        }

        if (await invitations.PeekAsync(session.UserId, token!, http.RequestAborted) is not { } unit)
        {
            return Invalid(http, token!);
        }

        return AuthFlowsEndpoints.Page(http, "Join a unit", $"""
            <p>You were invited to join <strong>{WebUtility.HtmlEncode(unit)}</strong>.</p>
            <form method="post" action="{Path}">
            <input type="hidden" name="csrf" value="{AuthFlowsEndpoints.NewCsrf(http)}">
            <input type="hidden" name="token" value="{WebUtility.HtmlEncode(token)}">
            <button type="submit">Join</button>
            </form>
            """);
    }

    private static async Task<IResult> Submit(HttpContext http, IOrganizationContextAccessor organization, [FromServices] IUnitInvitationPort invitations, [FromServices] ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(http.RequestAborted) : null;
        var token = form?["token"].ToString();
        if (form is null || !AuthFlowsEndpoints.HasValidCsrf(http, form["csrf"].ToString()) || !OwnerRecoveryEndpoints.IsToken(token))
        {
            return Results.BadRequest();
        }

        if (await sessions.ValidateAsync(current.OrganizationId.Value, http.Request.Cookies[SessionCookies.Name], http.RequestAborted) is not { } session)
        {
            return Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(Path + "?token=" + token));
        }

        return await invitations.AcceptAsync(session.UserId, token!, http.RequestAborted)
            ? AuthFlowsEndpoints.Page(http, "You have joined", "<p>You are now a member of the unit. Return to your application to continue.</p>")
            : Invalid(http, token!);
    }

    // The way to another account is offered for every failure, so that offering it says nothing about the link.
    private static IResult Invalid(HttpContext http, string token) =>
        AuthFlowsEndpoints.Page(http, "Invitation not valid", $"""
            <p class="error" role="alert">The invitation is invalid, has expired or is for another account.</p>
            <p><a href="/auth/login?return_url={WebUtility.HtmlEncode(Uri.EscapeDataString(Path + "?token=" + token))}">Sign in with another account</a></p>
            """);
}
