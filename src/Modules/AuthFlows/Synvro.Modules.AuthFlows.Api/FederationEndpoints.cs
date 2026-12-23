using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OidcFederation.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// Sign-in with an external provider (FR-FED-002, FR-FED-003): out to the provider and back. Module 014 checks what comes back; from there on the sign-in follows the same second-step,
/// session-limit and forced-change rules as a password one.
/// </summary>
internal static class FederationLoginEndpoints
{
    /// <summary>Lax, because the browser returns from another site; it holds nothing but the value the return is checked against.</summary>
    public const string Cookie = "__Host-synvro_fed";

    public const string Failure = "Signing in with that provider did not work. Try again, or sign in another way.";

    public static void MapFederationLogin(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/auth/federation/{alias}/start", Start).ExcludeFromDescription().Limited();
        endpoints.MapGet("/auth/federation/{alias}/callback", Callback).ExcludeFromDescription().Limited();
    }

    private static CookieOptions Options() => new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromMinutes(10), IsEssential = true };

    private static async Task<IResult> Start(HttpContext http, string alias, string? return_url, IOrganizationContextAccessor organization)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!AuthFlowsEndpoints.IsSafeReturnUrl(return_url) || http.RequestServices.GetService<IFederatedSignIn>() is not { } federation)
        {
            return Results.BadRequest();
        }

        if (await federation.StartAsync(current.OrganizationId.Value, alias, current.Issuer, return_url!, http.RequestAborted) is not { } start)
        {
            return Results.NotFound();
        }

        if (start.Unavailable)
        {
            await AuthFlowsEndpoints.OfferProvidersAsync(http, current.OrganizationId.Value);
            return AuthFlowsEndpoints.Render(http, return_url!, string.Empty, $"{start.ProviderName} is not available right now. Sign in another way, or try again later.");
        }

        http.Response.Cookies.Append(Cookie, start.Binder!, Options());
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Redirect(start.Redirect!.AbsoluteUri);
    }

    private static async Task<IResult> Callback(HttpContext http, string alias, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (http.RequestServices.GetService<IFederatedSignIn>() is not { } federation)
        {
            return Results.BadRequest();
        }

        var query = http.Request.Query;
        var binder = http.Request.Cookies[Cookie];
        http.Response.Cookies.Delete(Cookie, new CookieOptions { Secure = true, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Lax });
        var organizationId = current.OrganizationId.Value;
        var result = await federation.CompleteAsync(organizationId, alias, current.Issuer, binder, query["state"], query["code"], query["error"], query["iss"], http.RequestAborted);
        switch (result)
        {
            case FederationResult.SignedIn signedIn:
                return await SignInAsync(http, federation, sessions, organizationId, current.Slug, signedIn);
            case FederationResult.LinkNeeded link:
                await AuthFlowsEndpoints.OfferProvidersAsync(http, organizationId);
                var account = link.Account is null ? string.Empty : $" ({link.Account})";
                return AuthFlowsEndpoints.Render(http, link.ReturnUrl, string.Empty, error: null, link: link.LinkToken,
                    notice: $"To connect your {link.ProviderName} account{account}, sign in with the account you have here. If you have none, ask your administrator.");
            case FederationResult.Failed { ReturnUrl: { } returnUrl }:
                await AuthFlowsEndpoints.OfferProvidersAsync(http, organizationId);
                return AuthFlowsEndpoints.Render(http, returnUrl, string.Empty, Failure);
            default:
                return AuthFlowsEndpoints.Page(http, "Sign in", $"<p class=\"error\" role=\"alert\">{Failure}</p>\n<p>Go back to the application you were signing in to and start again.</p>");
        }
    }

    private static async Task<IResult> SignInAsync(HttpContext http, IFederatedSignIn federation, ISessionService sessions, Guid organizationId, string slug, FederationResult.SignedIn signedIn)
    {
        var (userId, returnUrl) = (signedIn.UserId, signedIn.ReturnUrl);
        if (http.RequestServices.GetService<IMfaService>() is { } mfa)
        {
            var enrolled = (await AuthFlowsEndpoints.EnrolledAsync(http, organizationId, userId)).Count > 0;
            if (enrolled || await AuthFlowsEndpoints.MfaRequiredAsync(http, organizationId, userId, returnUrl))
            {
                var started = enrolled ? null : await AuthFlowsEndpoints.BeginEnrollmentAsync(http, organizationId, userId, slug, "account");
                if (!enrolled && started is null)
                {
                    return AuthFlowsEndpoints.Render(http, returnUrl, string.Empty, Failure);
                }

                var challenge = await mfa.CreateLoginChallengeAsync(organizationId, userId, http.RequestAborted);
                await federation.MarkChallengeAsync(organizationId, userId, challenge, http.RequestAborted);
                AuthFlowsEndpoints.SetChallengeCookie(http, challenge);
                return enrolled
                    ? AuthFlowsEndpoints.Render(http, returnUrl, string.Empty, error: null, mfa: true)
                    : AuthFlowsEndpoints.EnrollmentPage(http, returnUrl, started!.Value.Method, started.Value.Enrollment, error: null);
            }
        }

        return await AuthFlowsEndpoints.CompleteAsync(http, sessions, organizationId, userId, ["fed"], returnUrl);
    }
}
