using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Consent.Contracts;
using Synvro.Modules.Sessions.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Synvro.Modules.Protocol.Infrastructure;

public static class ProtocolEndpoints
{
    /// <summary>The session cookie of the organization (set by module 009's login). <c>__Host-</c>: Secure, no Domain, Path=/.</summary>
    public const string SessionCookie = Synvro.Modules.Sessions.Contracts.SessionCookies.Name;

    public const string LoginPath = "/auth/login";

    public const string ConsentPath = "/auth/consent";

    public static IEndpointRouteBuilder MapProtocolEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapMethods("/connect/authorize", ["GET", "POST"], AuthorizeAsync).ExcludeFromDescription();
        endpoints.MapMethods("/connect/logout", ["GET", "POST"], (Delegate)EndSessionAsync).ExcludeFromDescription();
        endpoints.MapMethods("/connect/userinfo", ["GET", "POST"], (Delegate)UserInfoAsync).ExcludeFromDescription();
        return endpoints;
    }

    /// <summary>
    /// Userinfo (FR-OID-003): OpenIddict has already validated the access token against the stores, so a revoked, expired or foreign token never gets here (401). Claims follow
    /// the granted scopes (FR-OID-004). A client credentials token has no user and is refused.
    /// </summary>
    private static async Task<IResult> UserInfoAsync(HttpContext http, IOrganizationContextAccessor organization, Synvro.Modules.UsersCredentials.Contracts.IUserProfileReader profiles)
    {
        var result = await http.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        if (result.Principal?.GetClaim(Claims.Subject) is not { } subject || result.Principal.HasScope(Scopes.OpenId) is false || !Guid.TryParse(subject, out _))
        {
            return Results.Challenge(
                new AuthenticationProperties(new Dictionary<string, string?> { [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InsufficientScope }),
                [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
        }

        // A user who is no longer Active (suspended, deleted) is refused even with a token that is still valid (FR-OID-007, BR-012).
        if (organization.Current is not { } current || await profiles.FindAsync(current.OrganizationId.Value, Guid.Parse(subject), http.RequestAborted) is not { } profile)
        {
            return Results.Challenge(
                new AuthenticationProperties(new Dictionary<string, string?> { [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidToken }),
                [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
        }

        var claims = new Dictionary<string, object> { [Claims.Subject] = subject };
        foreach (var (type, value) in ScopeClaims.For(profile, result.Principal.GetScopes()))
        {
            claims[type] = type == Claims.EmailVerified ? value == "true" : value;
        }

        foreach (var (type, values) in await AuthorizationClaims.ForAsync(http.RequestServices, current.OrganizationId.Value, Guid.Parse(subject), result.Principal.GetScopes(), http.RequestAborted))
        {
            claims[type] = values;
        }

        foreach (var (type, value) in await ScopeMappedClaims.ForAsync(http.RequestServices, current.OrganizationId.Value, Guid.Parse(subject), result.Principal.GetScopes(), http.RequestAborted))
        {
            claims[type] = value;
        }

        return Results.Json(claims);
    }

    /// <summary>
    /// The authorization endpoint after OpenIddict validated the request (FR-AUT-003): without a valid session of this organization the user goes to the login page and returns here;
    /// <c>prompt=none</c> answers <c>login_required</c> instead; <c>prompt=login</c>, an exceeded <c>max_age</c> and, for admin access, a sign-in past <see cref="AdminBearer.SignInMaxAge"/> force a new login. With a session a code is issued.
    /// </summary>
    private static async Task<IResult> AuthorizeAsync(
        HttpContext http,
        IOrganizationContextAccessor organization,
        ISessionService sessions,
        TimeProvider time,
        IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations,
        Stores.ProtocolDbContext db,
        Synvro.Modules.Protocol.Contracts.IProtocolClientDirectory directory)
    {
        var request = http.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        var session = await sessions.ValidateAsync(current.OrganizationId.Value, http.Request.Cookies[SessionCookie], http.RequestAborted);
        var tooOld = session is not null && request.MaxAge is { } maxAge && time.GetUtcNow() - session.AuthTime > TimeSpan.FromSeconds(maxAge);
        // Admin access is not given on a sign-in older than the administrators' limit (AS-SES-20); the same session still serves requests without the admin scope.
        var tooOldForAdmin = session is not null && request.GetScopes().Contains(AdminBearer.Scope) && AdminBearer.TimeLeft(session.AuthTime, time.GetUtcNow()) <= TimeSpan.Zero;
        // An application that requires MFA (FR-MFA-004) does not accept a session that did not pass a second factor: the user goes back through the login, where an enrolled user is challenged and others enrol.
        var client = request.ClientId is { } clientId ? await directory.FindAsync(current.OrganizationId.Value, clientId, http.RequestAborted) : null;
        // The same for a person whose unit requires MFA (FR-ORG-005).
        var needsMfa = session is not null
            && ((!session.Amr.Contains("mfa") && (client?.MfaRequired == true || Synvro.Modules.Protocol.Contracts.AcrValues.AsksForSecondFactor(request.AcrValues)))
                || !await UnitMfaGate.AllowsAsync(http.RequestServices, session.Amr, current.OrganizationId.Value, session.UserId, http.RequestAborted));
        var mustLogin = session is null || request.HasPromptValue(PromptValues.Login) || tooOld || tooOldForAdmin || needsMfa;
        if (mustLogin)
        {
            if (request.HasPromptValue(PromptValues.None))
            {
                return Results.Forbid(
                    new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.LoginRequired,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The user must authenticate.",
                    }),
                    [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
            }

            return Results.Redirect($"{LoginPath}?return_url={Uri.EscapeDataString(ReturnUrl(http))}");
        }

        // Before consent: nobody is asked to share with an application they may not use (AS-APP-08).
        if (!await AssignmentGate.AllowsAsync(http.RequestServices, client, current.OrganizationId.Value, session!.UserId, http.RequestAborted))
        {
            return Refuse(Errors.AccessDenied, "The user is not assigned to this application.");
        }

        // AS-APP-38: before consent, so nobody is asked about a scope they would not get.
        var granted = await ScopePermissionGate.AllowedAsync(http.RequestServices, current.OrganizationId.Value, session!.UserId, [.. request.GetScopes()], http.RequestAborted);

        // Consent (FR-CNS-001, FR-CNS-002). The platform's own sign-in clients are never asked about and never recorded.
        if (client is null || (!client.MayActAsAdministrator && !client.IsAccountPortal))
        {
            if (http.RequestServices.GetService<IAuthorizationConsent>() is { } consent && client?.ApplicationId is { } applicationId)
            {
                var returnUrl = ReturnUrl(http);
                var answer = await consent.EvaluateAsync(
                    new ConsentRequest(current.OrganizationId.Value, session!.UserId, session.SessionId, applicationId, client.ConsentMode, granted, returnUrl, request.HasPromptValue(PromptValues.Consent)),
                    http.Request.Cookies[IAuthorizationConsent.DecisionCookie],
                    http.RequestAborted);
                if (answer.Outcome == ConsentOutcome.Ask && !request.HasPromptValue(PromptValues.None))
                {
                    return Results.Redirect($"{ConsentPath}?return_url={Uri.EscapeDataString(returnUrl)}");
                }

                if (answer.Outcome != ConsentOutcome.Granted)
                {
                    return answer.Outcome == ConsentOutcome.Ask
                        ? Refuse(Errors.ConsentRequired, "The user must give consent.")
                        : Refuse(Errors.AccessDenied, "The user did not give consent.");
                }

                http.Response.Cookies.Delete(IAuthorizationConsent.DecisionCookie, new CookieOptions { Secure = true, Path = "/", SameSite = SameSiteMode.Strict, HttpOnly = true });
                granted = answer.Scopes;
            }
            else if (client?.FirstParty != true)
            {
                return Refuse(Errors.AccessDenied, "User consent is required and is not available.");
            }
        }

        var identity = new ClaimsIdentity("Synvro.Protocol", Claims.Name, Claims.Role);
        identity.AddClaim(new Claim(Claims.Subject, session!.UserId.ToString()).SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));
        identity.AddClaim(new Claim(Claims.AuthenticationTime, session.AuthTime.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64).SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));
        identity.AddClaim(new Claim("sid", session.SessionId.ToString()).SetDestinations(Destinations.IdentityToken));
        foreach (var method in session.Amr)
        {
            identity.AddClaim(new Claim(Claims.AuthenticationMethodReference, method).SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));
        }

        var principal = new ClaimsPrincipal(identity);
        principal.SetScopes(granted);

        // One authorization per sign-in is the token family: every code and refresh token of it carries its id, and reuse revokes it (AS-OID-04).
        var application = await applications.FindByClientIdAsync(request.ClientId!, http.RequestAborted) ?? throw new InvalidOperationException("The application mirror is missing.");
        var authorization = await authorizations.CreateAsync(principal, session.UserId.ToString(), await applications.GetIdAsync(application, http.RequestAborted) ?? throw new InvalidOperationException(), AuthorizationTypes.Permanent, principal.GetScopes(), http.RequestAborted);
        var authorizationId = await authorizations.GetIdAsync(authorization, http.RequestAborted);
        principal.SetAuthorizationId(authorizationId);
        await db.Set<Stores.OidcAuthorization>().Where(a => a.Id == Guid.Parse(authorizationId!)).ExecuteUpdateAsync(u => u.SetProperty(a => a.SessionId, session.SessionId), http.RequestAborted);
        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// RP-initiated logout (FR-OID-003, FR-AUT-004): the <c>id_token_hint</c> and the <c>client_id</c> of its client (OpenIddict refuses a hint without it) (signed by this organization) proves which client asks and which user; it must belong to the user of the session.
    /// <c>post_logout_redirect_uri</c> must equal a URI registered for that client exactly (AB-04), otherwise nothing is ended and nothing is redirected. Without a hint nothing happens:
    /// a logout anyone could trigger is a nuisance, and the confirmation page for that case is not built yet.
    /// </summary>
    private static async Task<IResult> EndSessionAsync(
        HttpContext http,
        IOrganizationContextAccessor organization,
        ISessionService sessions,
        Synvro.Modules.Protocol.Contracts.IProtocolClientDirectory directory,
        Synvro.Modules.Protocol.Contracts.ISessionTokenRevoker revoker)
    {
        var request = http.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        var hint = (await http.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme)).Principal;
        var clientId = hint?.GetAudiences().FirstOrDefault() ?? hint?.GetPresenters().FirstOrDefault();
        if (hint is null || clientId is null || !Guid.TryParse(hint.GetClaim(Claims.Subject), out var hintUser))
        {
            return Results.BadRequest();
        }

        string? redirect = null;
        if (!string.IsNullOrEmpty(request.PostLogoutRedirectUri))
        {
            var application = await directory.FindAsync(current.OrganizationId.Value, clientId, http.RequestAborted);
            if (application?.PostLogoutUris?.Contains(request.PostLogoutRedirectUri, StringComparer.Ordinal) != true)
            {
                return Results.BadRequest();
            }

            redirect = request.PostLogoutRedirectUri;
        }

        var token = http.Request.Cookies[SessionCookie];
        if (!string.IsNullOrEmpty(token))
        {
            var session = await sessions.ValidateAsync(current.OrganizationId.Value, token, http.RequestAborted);
            if (session is not null && session.UserId != hintUser)
            {
                return Results.BadRequest();
            }

            await sessions.RevokeAsync(current.OrganizationId.Value, token, http.RequestAborted);
            if (session is not null)
            {
                await revoker.RevokeForSessionAsync(current.OrganizationId.Value, session.SessionId, http.RequestAborted);
            }
        }

        http.Response.Cookies.Delete(SessionCookie, new CookieOptions { Secure = true, Path = "/", SameSite = SameSiteMode.Lax, HttpOnly = true });
        http.Response.Headers.CacheControl = "no-store";
        if (redirect is not null)
        {
            return Results.Redirect(string.IsNullOrEmpty(request.State) ? redirect : Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(redirect, "state", request.State));
        }

        var nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        http.Response.Headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'nonce-{nonce}'; base-uri 'none'; frame-ancestors 'none'";
        return Results.Content("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>Signed out</title><style nonce=\"" + nonce + "\">body{font:0.9375rem/1.5 system-ui,sans-serif;background:#f2f4f7;color:#101828;margin:0;display:grid;min-height:100vh;place-items:center}main{background:#fff;padding:2rem;border:1px solid #e4e7ec;border-radius:.75rem}</style></head><body><main><p>You have been signed out.</p></main></body></html>", "text/html");
    }

    private static IResult Refuse(string error, string description) => Results.Forbid(
        new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
        }),
        [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);

    /// <summary>The authorize request as a relative GET URL for the login page to return to; <c>prompt=login</c> is dropped so the user does not loop.</summary>
    private static string ReturnUrl(HttpContext http)
    {
        IEnumerable<KeyValuePair<string, StringValues>> parameters = http.Request.HasFormContentType ? http.Request.Form : http.Request.Query;
        var builder = new StringBuilder();
        foreach (var (key, values) in parameters)
        {
            var value = values.ToString();
            if (key == Parameters.Prompt)
            {
                value = string.Join(' ', value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(p => p != PromptValues.Login));
                if (value.Length == 0)
                {
                    continue;
                }
            }

            builder.Append(builder.Length == 0 ? '?' : '&').Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
        }

        return "/connect/authorize" + builder;
    }
}
