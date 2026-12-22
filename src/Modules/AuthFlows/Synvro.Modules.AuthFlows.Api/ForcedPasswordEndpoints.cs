using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// The step between a completed sign-in and its session when the password must be replaced (FR-USR-003, AS-USR-39, AS-USR-40). It comes after the second step and the forced
/// enrolment. Who is changing, and how they authenticated, come only from the one-time cookie set then; the form carries neither.
/// </summary>
internal static class ForcedPasswordPages
{
    public const string Path = "/auth/login/password";

    /// <summary>Holds the step between the sign-in and the new password; short-lived, HttpOnly, never sent cross-site.</summary>
    public const string Cookie = "__Host-synvro_password";

    public static void MapForcedPasswordEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, Show).ExcludeFromDescription();
        endpoints.MapPost(Path, Submit).ExcludeFromDescription().DisableAntiforgery().Limited();
    }

    /// <summary>True when no session may be created yet; the browser then has the cookie of the step. Without the service nothing signs in, rather than skipping the step.</summary>
    public static async Task<bool> HoldBackAsync(HttpContext http, Guid organizationId, Guid userId, IReadOnlyList<string> amr)
    {
        if (await http.RequestServices.GetRequiredService<IForcedPasswordChange>().BeginAsync(organizationId, userId, amr, http.RequestAborted) is not { } challenge)
        {
            return false;
        }

        var options = Options();
        options.MaxAge = IForcedPasswordChange.Lifetime;
        http.Response.Cookies.Append(Cookie, challenge, options);
        return true;
    }

    public static async Task<IResult> FormAsync(HttpContext http, Guid organizationId, string returnUrl, string? error)
    {
        var minimum = await AuthFlowsEndpoints.PasswordMinimumAsync(http, organizationId);
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        return AuthFlowsEndpoints.Page(http, "Choose a new password", $"""
            {(error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{WebUtility.HtmlEncode(error)}</p>")}
            <p>You must choose a new password before you can continue. Use at least {minimum} characters.</p>
            <form method="post" action="{Path}">
            <input type="hidden" name="csrf" value="{csrf}">
            <input type="hidden" name="return_url" value="{WebUtility.HtmlEncode(returnUrl)}">
            <label for="password">New password</label>
            <input id="password" name="password" type="password" autocomplete="new-password" minlength="{minimum}" maxlength="128" required autofocus>
            <label for="confirm">New password again</label>
            <input id="confirm" name="confirm" type="password" autocomplete="new-password" minlength="{minimum}" maxlength="128" required>
            <button type="submit">Save and sign in</button>
            </form>
            """);
    }

    private static CookieOptions Options() => new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true };

    private static IResult StartOver(HttpContext http, string returnUrl)
    {
        http.Response.Cookies.Delete(Cookie, Options());
        return Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl));
    }

    private static async Task<IResult> Show(HttpContext http, IOrganizationContextAccessor organization, IForcedPasswordChange forced, string? return_url)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!AuthFlowsEndpoints.IsSafeReturnUrl(return_url))
        {
            return Results.BadRequest();
        }

        return await forced.IsOpenAsync(current.OrganizationId.Value, http.Request.Cookies[Cookie], http.RequestAborted)
            ? await FormAsync(http, current.OrganizationId.Value, return_url!, error: null)
            : StartOver(http, return_url!);
    }

    private static async Task<IResult> Submit(HttpContext http, IOrganizationContextAccessor organization, IForcedPasswordChange forced, ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!http.Request.HasFormContentType)
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var returnUrl = form["return_url"].ToString();
        if (!AuthFlowsEndpoints.HasValidCsrf(http, form["csrf"].ToString()) || !AuthFlowsEndpoints.IsSafeReturnUrl(returnUrl))
        {
            return Results.BadRequest();
        }

        var organizationId = current.OrganizationId.Value;
        var challenge = http.Request.Cookies[Cookie];
        if (!await forced.IsOpenAsync(organizationId, challenge, http.RequestAborted))
        {
            return StartOver(http, returnUrl);
        }

        var password = form["password"].ToString();
        if (!string.Equals(password, form["confirm"].ToString(), StringComparison.Ordinal))
        {
            return await FormAsync(http, organizationId, returnUrl, "The two new passwords do not match.");
        }

        var changed = await forced.CompleteAsync(organizationId, challenge, password, http.RequestAborted);
        if (changed.IsFailure)
        {
            return changed.Error.Code == ForcedPasswordChangeErrors.Over ? StartOver(http, returnUrl) : await FormAsync(http, organizationId, returnUrl, changed.Error.Message);
        }

        http.Response.Cookies.Delete(Cookie, Options());
        return await AuthFlowsEndpoints.StartSessionAsync(http, sessions, organizationId, changed.Value.UserId, changed.Value.Amr)
            ? Results.Redirect(returnUrl)
            : AuthFlowsEndpoints.SessionLimitPage(http, returnUrl);
    }
}
