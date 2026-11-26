using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// Invitation page (T-INV): the link from the invitation email opens a form to choose the first password. Same shell, CSRF and CSP as the login. Policy messages are shown; every problem with
/// the link is one generic page, so a link says nothing about who was invited.
/// </summary>
public static class InvitationEndpoints
{
    public static IEndpointRouteBuilder MapInvitationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/auth/accept-invitation", Show).ExcludeFromDescription();
        endpoints.MapPost("/auth/accept-invitation", Submit).ExcludeFromDescription().DisableAntiforgery().Limited();
        return endpoints;
    }

    private static async Task<IResult> Show(HttpContext http, IOrganizationContextAccessor organization, string? token) =>
        organization.Current is null ? Results.StatusCode(StatusCodes.Status421MisdirectedRequest)
        : string.IsNullOrEmpty(token) || token.Length > PasswordResetEndpoints.MaxTokenLength ? Results.BadRequest()
        : await FormPage(http, token, null);

    private static async Task<IResult> Submit(HttpContext http, IOrganizationContextAccessor organization, IInvitationPort invitations)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(http.RequestAborted) : null;
        if (form is null || !AuthFlowsEndpoints.HasValidCsrf(http, form["csrf"].ToString()))
        {
            return Results.BadRequest();
        }

        var token = form["token"].ToString();
        var password = form["password"].ToString();
        if (token.Length is 0 or > PasswordResetEndpoints.MaxTokenLength || password.Length > AuthFlowsEndpoints.MaxPasswordLength)
        {
            return Results.BadRequest();
        }

        if (!string.Equals(password, form["confirm"].ToString(), StringComparison.Ordinal))
        {
            return await FormPage(http, token, "The two passwords do not match.");
        }

        var result = await invitations.RedeemAsync(current.OrganizationId.Value, token, password, http.RequestAborted);
        if (result.IsSuccess)
        {
            return AuthFlowsEndpoints.Page(http, "Account ready", "<p>Your password is set and your email address is confirmed. Return to your application to sign in.</p>");
        }

        return result.Error.Code.StartsWith("user.password_", StringComparison.Ordinal)
            ? await FormPage(http, token, result.Error.Message)
            : AuthFlowsEndpoints.Page(http, "Invitation not valid", "<p class=\"error\" role=\"alert\">The invitation is invalid or has expired. Ask your administrator to send a new one.</p>");
    }

    private static async Task<IResult> FormPage(HttpContext http, string token, string? error)
    {
        var minimum = await AuthFlowsEndpoints.PasswordMinimumAsync(http, http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current!.OrganizationId.Value);
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        return AuthFlowsEndpoints.Page(http, "Set your password", $"""
            {(error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{WebUtility.HtmlEncode(error)}</p>")}
            <form method="post" action="/auth/accept-invitation">
            <input type="hidden" name="csrf" value="{csrf}">
            <input type="hidden" name="token" value="{WebUtility.HtmlEncode(token)}">
            <label for="password">Password (at least {minimum} characters)</label>
            <input id="password" name="password" type="password" autocomplete="new-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" minlength="{minimum}" required autofocus>
            <label for="confirm">Repeat the password</label>
            <input id="confirm" name="confirm" type="password" autocomplete="new-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" required>
            <button type="submit">Create my account</button>
            </form>
            """);
    }
}
