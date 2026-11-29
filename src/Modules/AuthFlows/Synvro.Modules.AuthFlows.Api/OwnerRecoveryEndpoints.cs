using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// FR-RLM-009, for an account that already exists: the link alone gives nothing. Its holder signs in through the normal login (second step and lockout included), after the link
/// was sent, as the account it is for, and then confirms. Every problem with the link is one generic page.
/// </summary>
public static class OwnerRecoveryEndpoints
{
    public const string Path = "/auth/accept-owner-recovery";

    public static IEndpointRouteBuilder MapOwnerRecoveryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet(Path, Show).ExcludeFromDescription().Limited();
        endpoints.MapPost(Path, Submit).ExcludeFromDescription().DisableAntiforgery().Limited();
        return endpoints;
    }

    private static async Task<IResult> Show(
        HttpContext http, IOrganizationContextAccessor organization, [FromServices] IInvitationPort invitations, [FromServices] ISessionService sessions, string? token)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!IsToken(token))
        {
            return Results.BadRequest();
        }

        var organizationId = current.OrganizationId.Value;
        var (refusal, _) = await CheckAsync(http, organizationId, token!, invitations, sessions);
        return refusal ?? AuthFlowsEndpoints.Page(http, "Become an owner", $"""
            <p>Your platform operator asked to make this account an owner of the organization. An owner can administer all of it. Continue only if you asked for this.</p>
            <form method="post" action="{Path}">
            <input type="hidden" name="csrf" value="{AuthFlowsEndpoints.NewCsrf(http)}">
            <input type="hidden" name="token" value="{WebUtility.HtmlEncode(token)}">
            <button type="submit">Become an owner</button>
            </form>
            """);
    }

    private static async Task<IResult> Submit(
        HttpContext http, IOrganizationContextAccessor organization, [FromServices] IInvitationPort invitations, [FromServices] ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(http.RequestAborted) : null;
        var token = form?["token"].ToString();
        if (form is null || !AuthFlowsEndpoints.HasValidCsrf(http, form["csrf"].ToString()) || !IsToken(token))
        {
            return Results.BadRequest();
        }

        var organizationId = current.OrganizationId.Value;
        var (refusal, userId) = await CheckAsync(http, organizationId, token!, invitations, sessions);
        if (refusal is not null)
        {
            return refusal;
        }

        return (await invitations.AcceptRecoveryAsync(organizationId, token, userId, http.RequestAborted)).IsSuccess
            ? AuthFlowsEndpoints.Page(http, "Ownership confirmed", "<p>You are now an owner of this organization. Sign in to its console to continue, and review who else can administer it.</p>")
            : Invalid(http);
    }

    /// <summary>What to answer instead of going on; otherwise the user who signed in through the link.</summary>
    private static async Task<(IResult? Refusal, Guid UserId)> CheckAsync(HttpContext http, Guid organizationId, string token, IInvitationPort invitations, ISessionService sessions)
    {
        if (await invitations.PeekRecoveryAsync(organizationId, token, http.RequestAborted) is not { } link)
        {
            return (Invalid(http), default);
        }

        var session = await sessions.ValidateAsync(organizationId, http.Request.Cookies[SessionCookies.Name], http.RequestAborted);
        // A session from before the link was sent does not count: an unattended browser must not be enough.
        if (session is null || session.AuthTime < link.LinkIssuedAt)
        {
            return (Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(Path + "?token=" + token)), default);
        }

        if (session.UserId != link.UserId)
        {
            return (AuthFlowsEndpoints.Page(http, "Another account", $"""
                <p class="error" role="alert">This link is for a different account than the one you are signed in with.</p>
                <p><a href="/auth/login?return_url={WebUtility.HtmlEncode(Uri.EscapeDataString(Path + "?token=" + token))}">Sign in with another account</a></p>
                """), default);
        }

        return (null, session.UserId);
    }

    private static IResult Invalid(HttpContext http) =>
        AuthFlowsEndpoints.Page(http, "Link not valid", "<p class=\"error\" role=\"alert\">The link is invalid or has expired. Ask your platform operator what to do.</p>");

    /// <summary>The shape of a token this product issues.</summary>
    internal static bool IsToken(string? token) =>
        token is { Length: > 0 and <= PasswordResetEndpoints.MaxTokenLength } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
