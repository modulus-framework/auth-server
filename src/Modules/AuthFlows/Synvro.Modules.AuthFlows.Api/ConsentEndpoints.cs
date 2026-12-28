using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Consent.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// The consent screen (FR-CNS-001): server-rendered, no script. What is asked comes from the authorization request in <c>return_url</c>, which the authorization endpoint validates again afterwards;
/// this page grants only scopes that request names and the application may have, to the signed-in person, and never redirects anywhere but back to the authorization endpoint.
/// </summary>
internal static class ConsentPages
{
    private const string Path = "/auth/consent";

    private sealed record Screen(ConsentRequest Request, ProtocolApplication Application);

    public static void MapConsentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, Show).ExcludeFromDescription();
        endpoints.MapPost(Path, Submit).ExcludeFromDescription().DisableAntiforgery().Limited();
    }

    // Fixed English text for the built-in scopes; a registered scope is shown with the organization's texts (FR-APP-005), any other by its name.
    private static string? BuiltInText(string scope) => scope switch
    {
        "openid" => "Know who you are",
        "profile" => "See your name, username, language and time zone",
        "email" => "See your email address",
        "offline_access" => "Keep this access when you are not using it",
        "roles" => "See the roles you hold in this organization",
        "permissions" => "See what you are permitted to do in this organization's applications",
        "groups" => "See the groups you are in",
        _ => null,
    };

    /// <summary>The request behind the screen, or the answer to give instead.</summary>
    private static async Task<(Screen? Screen, IResult? Instead)> ReadAsync(HttpContext http, IOrganizationContextAccessor organization, string? returnUrl)
    {
        if (organization.Current is not { } current)
        {
            return (null, Results.StatusCode(StatusCodes.Status421MisdirectedRequest));
        }

        const string Authorize = "/connect/authorize?";
        if (!AuthFlowsEndpoints.IsSafeReturnUrl(returnUrl) || !returnUrl!.StartsWith(Authorize, StringComparison.Ordinal))
        {
            return (null, Results.BadRequest());
        }

        var sessions = http.RequestServices.GetRequiredService<ISessionService>();
        if (await sessions.ValidateAsync(current.OrganizationId.Value, http.Request.Cookies[SessionCookies.Name], http.RequestAborted) is not { } session)
        {
            return (null, Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl)));
        }

        var query = QueryHelpers.ParseQuery(returnUrl[(Authorize.Length - 1)..]);
        var clientId = query.TryGetValue("client_id", out var id) ? id.ToString() : string.Empty;
        var scopes = (query.TryGetValue("scope", out var scope) ? scope.ToString() : string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToList();
        var prompt = query.TryGetValue("prompt", out var value) && value.ToString().Split(' ').Contains("consent");
        var application = await http.RequestServices.GetRequiredService<IProtocolClientDirectory>().FindAsync(current.OrganizationId.Value, clientId, http.RequestAborted);
        if (application?.ApplicationId is not { } applicationId || application.MayActAsAdministrator || application.IsAccountPortal || scopes.Any(s => !application.AllowedScopes.Contains(s)))
        {
            return (null, Results.BadRequest());
        }

        return (new Screen(new ConsentRequest(current.OrganizationId.Value, session.UserId, session.SessionId, applicationId, application.ConsentMode, scopes, returnUrl, prompt), application), null);
    }

    private static async Task<IResult> Show(HttpContext http, IOrganizationContextAccessor organization, string? return_url)
    {
        var (screen, instead) = await ReadAsync(http, organization, return_url);
        if (screen is null)
        {
            return instead!;
        }

        var ask = await http.RequestServices.GetRequiredService<IAuthorizationConsent>().ToAskAsync(screen.Request, http.RequestAborted);
        if (ask.Count == 0)
        {
            return Results.Redirect(return_url!);
        }

        var id = screen.Request.ApplicationId;
        var names = await http.RequestServices.GetRequiredService<IApplicationNames>().NamesAsync([id], http.RequestAborted);
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        static string E(string text) => WebUtility.HtmlEncode(text);
        var texts = await http.RequestServices.GetRequiredService<IScopeDescriptions>().ForAsync(screen.Request.OrganizationId, [.. ask.Where(s => BuiltInText(s) is null)], http.RequestAborted);
        string Describe(string scope)
        {
            var text = texts.GetValueOrDefault(scope);
            var title = E(BuiltInText(scope) ?? text?.DisplayName ?? scope);
            return text?.Description is { } description ? $"{title}<br><small>{E(description)}</small>" : title;
        }

        var choices = string.Concat(ask.Select(s => $"<label><input type=\"checkbox\" name=\"scopes\" value=\"{E(s)}\" checked> {Describe(s)}</label>\n"));
        return AuthFlowsEndpoints.Page(http, "Allow access", $"""
            <p><strong>{E(names.GetValueOrDefault(id) ?? "An application")}</strong> asks to:</p>
            <form method="post" action="{Path}">
            <input type="hidden" name="csrf" value="{csrf}">
            <input type="hidden" name="return_url" value="{E(return_url!)}">
            {choices}
            <button type="submit" name="decision" value="allow">Allow</button>
            <button type="submit" name="decision" value="deny">Deny</button>
            </form>
            """);
    }

    private static async Task<IResult> Submit(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (!http.Request.HasFormContentType)
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var returnUrl = form["return_url"].ToString();
        var decision = form["decision"].ToString();
        if (!AuthFlowsEndpoints.HasValidCsrf(http, form["csrf"].ToString()) || decision is not ("allow" or "deny"))
        {
            return Results.BadRequest();
        }

        var (screen, instead) = await ReadAsync(http, organization, returnUrl);
        if (screen is null)
        {
            return instead!;
        }

        IReadOnlyList<string>? approved = decision == "allow" ? [.. form["scopes"].OfType<string>()] : null;
        var decided = await http.RequestServices.GetRequiredService<IAuthorizationConsent>().DecideAsync(screen.Request, approved, http.RequestAborted);
        if (decided.Narrowed)
        {
            await http.RequestServices.GetRequiredService<IUserApplicationTokenRevoker>().RevokeForUserAndApplicationAsync(screen.Request.OrganizationId, screen.Request.UserId, screen.Request.ApplicationId, http.RequestAborted);
        }

        http.Response.Cookies.Append(IAuthorizationConsent.DecisionCookie, decided.Decision, new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true, MaxAge = IAuthorizationConsent.DecisionLifetime });
        return Results.Redirect(returnUrl);
    }
}
