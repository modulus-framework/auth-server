using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// The server-rendered login and logout pages (FR-AUT-001, FR-AUT-004, FR-AUT-005). No framework, no script: every value is HTML-encoded, the page carries a per-request nonce CSP and
/// is never cached, the CSRF token is a double-submit value in a <c>__Host-</c> cookie (no key ring to share between instances), and a successful login revokes any existing session
/// before creating the new one (no fixation, AS-AUT-11). Tenant theming and localisation come later through a same-origin stylesheet and message catalogues.
/// </summary>
public static class AuthFlowsEndpoints
{
    public const string CsrfCookie = "__Host-synvro_csrf";

    /// <summary>Holds the login challenge of module 010 between the password and the second step; short-lived, HttpOnly, never sent cross-site.</summary>
    public const string MfaCookie = "__Host-synvro_mfa";

    /// <summary>Says that this browser has completed a sign-in before (AS-USR-24). It signs nobody in: it only gives the browser its own count of wrong passwords.</summary>
    public const string BrowserCookie = "__Host-synvro_browser";
    public const int MaxCodeLength = 32;
    public const string MfaFailure = "The code is incorrect or has expired.";
    public const int MaxIdentifierLength = 254;
    public const int MaxPasswordLength = 128;
    /// <summary>Shown after a correct password (and second step) when the organization's limit of sessions per person is reached and its strategy is <c>block</c> (FR-SES-002, AS-SES-03).</summary>
    public const string SessionLimitReached = "You are signed in in too many places. Sign out of one of them and try again.";

    public const string GenericFailure = "The username or password is incorrect.";

    public static IEndpointRouteBuilder MapAuthFlowsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/auth/login", ShowLogin).ExcludeFromDescription();
        endpoints.MapPost("/auth/login", SubmitLogin).ExcludeFromDescription().DisableAntiforgery().Limited();
        endpoints.MapPost("/auth/login/enroll", SubmitEnrollment).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/login/mfa", SubmitMfa).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapFederationLogin();
        endpoints.MapForcedPasswordEndpoints();
        endpoints.MapUnitInvitationEndpoints();
        endpoints.MapConsentEndpoints();
        endpoints.MapDeviceStepEndpoints();
        endpoints.MapAccountPasswordApi();
        endpoints.MapAccountSessionsApi();
        endpoints.MapAccountDevicesApi();
        endpoints.MapAccountLinkedAccountsApi();
        endpoints.MapAccountMfaApi();
        endpoints.MapAccountProfileApi();
        endpoints.MapAccountLoginHistoryApi();
        endpoints.MapAccountConsentsApi();
        endpoints.MapAccountDataApi();
        endpoints.MapAccountSecurityEndpoints();
        endpoints.MapPasswordResetEndpoints();
        endpoints.MapInvitationEndpoints();
        endpoints.MapOwnerRecoveryEndpoints();
        endpoints.MapPost("/auth/logout", Logout).ExcludeFromDescription().DisableAntiforgery();
        return endpoints;
    }

    private const string RegistrationOpenItem = "synvro.authflows.registration_open";

    private static async Task<IResult> ShowLogin(HttpContext http, IOrganizationContextAccessor organization, string? return_url)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!IsSafeReturnUrl(return_url))
        {
            return Results.BadRequest();
        }

        // The link to the registration page is offered only where registration is allowed (FR-USR-002). Only the organization's policy is
        // asked: signing in must not depend on what registering needs, such as the mailer.
        if (http.RequestServices.GetService<IOrganizationRegistrationPolicy>() is { } registration)
        {
            http.Items[RegistrationOpenItem] = await registration.SelfRegistrationAsync(current.OrganizationId.Value, http.RequestAborted);
        }

        await OfferProvidersAsync(http, current.OrganizationId.Value);
        return Render(http, return_url!, LoginHint(return_url!), error: null);
    }

    /// <summary>The <c>login_hint</c> of the authorization request, to fill the username field with (FR-AUT-003). Only a hint: it is shown encoded and proves nothing.</summary>
    private static string LoginHint(string returnUrl) =>
        returnUrl.StartsWith("/connect/authorize?", StringComparison.Ordinal)
        && System.Web.HttpUtility.ParseQueryString(returnUrl[(returnUrl.IndexOf('?', StringComparison.Ordinal) + 1)..])["login_hint"] is { Length: <= MaxIdentifierLength } hint
        && !hint.Any(char.IsControl)
            ? hint
            : string.Empty;

    private static async Task<IResult> SubmitLogin(HttpContext http, IOrganizationContextAccessor organization, IPasswordAuthenticator authenticator, ISessionService sessions)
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
        var username = form["username"].ToString();
        var password = form["password"].ToString();
        // Present only in the form a return from a provider showed (FR-FED-003).
        var link = form["link"].ToString() is { Length: > 0 and <= 100 } offered ? offered : null;
        if (!CsrfValid(http, form["csrf"].ToString()) || !IsSafeReturnUrl(returnUrl) || username.Length > MaxIdentifierLength || password.Length > MaxPasswordLength)
        {
            return Results.BadRequest();
        }

        var result = await authenticator.AuthenticateAsync(current.OrganizationId.Value, username, password, http.Request.Cookies[BrowserCookie], http.RequestAborted);
        if (result.IsFailure)
        {
            // One message for every failure: unknown user, wrong password, inactive and locked accounts look the same (AS-AUT-01).
            await OfferProvidersAsync(http, current.OrganizationId.Value);
            return Render(http, returnUrl, username, GenericFailure, link: link);
        }

        var organizationId = current.OrganizationId.Value;
        // A user with an active authenticator is not signed in by the password alone: no session exists until the second step succeeds (FR-MFA-001, deny by default).
        // Every enrolled user is challenged. When the organization requires MFA (FR-MFA-004, settings.mfa.required) a user without an authenticator must set one up now: no session exists until that succeeds.
        // When it does not require MFA, a user without an authenticator signs in with the password alone.
        if (http.RequestServices.GetService(typeof(IMfaService)) is IMfaService mfa)
        {
            var userId = result.Value.UserId;
            // Every method the person has enrolled for the second step counts, whichever it is: 009 asks the registry and never names a method (FR-MFA-008).
            if (await EnrolledAsync(http, organizationId, userId) is { Count: > 0 })
            {
                await ChallengeAsync(http, mfa, organizationId, userId, link);
                return Render(http, returnUrl, string.Empty, error: null, mfa: true);
            }

            if (await MfaRequiredAsync(http, organizationId, userId, returnUrl))
            {
                var started = await BeginEnrollmentAsync(http, organizationId, userId, current.Slug, username.Trim());
                if (started is null)
                {
                    return Render(http, returnUrl, username, GenericFailure);
                }

                await ChallengeAsync(http, mfa, organizationId, userId, link);
                return EnrollmentPage(http, returnUrl, started.Value.Method, started.Value.Enrollment, error: null);
            }
        }

        // No second step: the password has proven who is linking.
        if (link is not null && Federation(http) is { } federation)
        {
            await federation.LinkAsync(organizationId, link, result.Value.UserId, http.RequestAborted);
        }

        return await CompleteAsync(http, sessions, organizationId, result.Value.UserId, ["pwd"], returnUrl);
    }

    /// <summary>MFA is required for an active platform administrator (FR-PLT-003, AS-PLT-06), when the organization or one of the person's units says so, or when the application this sign-in is for does (FR-MFA-004). The application comes from the <c>client_id</c> of the validated return URL, never from a separate field.</summary>
    internal static async Task<bool> MfaRequiredAsync(HttpContext http, Guid organizationId, Guid userId, string returnUrl)
    {
        if (http.RequestServices.GetService(typeof(Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource)) is Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource admins
            && await admins.RoleOfAsync(organizationId, userId, http.RequestAborted) is not null)
        {
            return true;
        }

        if (http.RequestServices.GetService(typeof(IOrganizationAuthPolicy)) is IOrganizationAuthPolicy policy && await policy.IsMfaRequiredAsync(organizationId, http.RequestAborted))
        {
            return true;
        }

        if (http.RequestServices.GetService(typeof(Synvro.Modules.UnitsGroups.Contracts.IUnitSignInPolicy)) is Synvro.Modules.UnitsGroups.Contracts.IUnitSignInPolicy units
            && await units.IsMfaRequiredAsync(organizationId, userId, http.RequestAborted))
        {
            return true;
        }

        var query = returnUrl.IndexOf('?', StringComparison.Ordinal) is var i and >= 0 ? System.Web.HttpUtility.ParseQueryString(returnUrl[(i + 1)..]) : null;
        // The application may ask for it in this one request (acr_values, FR-AUT-003).
        if (Synvro.Modules.Protocol.Contracts.AcrValues.AsksForSecondFactor(query?["acr_values"]))
        {
            return true;
        }

        return query?["client_id"] is { Length: > 0 } clientId
            && http.RequestServices.GetService(typeof(Synvro.Modules.Protocol.Contracts.IProtocolClientDirectory)) is Synvro.Modules.Protocol.Contracts.IProtocolClientDirectory directory
            && (await directory.FindAsync(organizationId, clientId, http.RequestAborted))?.MfaRequired == true;
    }

    /// <summary>The minimum length the organization asks of a new password, for the pages that ask for one. Module 004 enforces it; this is what the page says.</summary>
    internal static async Task<int> PasswordMinimumAsync(HttpContext http, Guid organizationId) =>
        http.RequestServices.GetService(typeof(IOrganizationPasswordPolicy)) is IOrganizationPasswordPolicy policy
            ? await policy.MinimumLengthAsync(organizationId, http.RequestAborted)
            : IOrganizationPasswordPolicy.Floor;

    internal static void SetChallengeCookie(HttpContext http, string challenge) =>
        http.Response.Cookies.Append(MfaCookie, challenge, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            MaxAge = TimeSpan.FromMinutes(5),
            IsEssential = true,
        });

    /// <summary>The methods a person without one may enrol at sign-in: second-step methods that declare the enrol ceremony, strongest first (FR-MFA-008).</summary>
    private static IReadOnlyList<IAuthenticator> EnrollableMethods(HttpContext http) =>
        http.RequestServices.GetService(typeof(IAuthenticatorRegistry)) is IAuthenticatorRegistry registry
            ? [.. registry.With(AuthenticatorRole.Secondary).Where(m => m.Descriptor.Ceremonies.Contains(AuthenticatorCeremony.Enroll)).OrderByDescending(m => m.Descriptor.Assurance.Strength)]
            : [];

    /// <summary>Starts enrolment with the first method that can (one that cannot, or whose person has it already, answers null). Null when none can.</summary>
    internal static async Task<(IAuthenticator Method, AuthenticatorEnrollment Enrollment)?> BeginEnrollmentAsync(HttpContext http, Guid organizationId, Guid userId, string issuer, string accountName)
    {
        foreach (var method in EnrollableMethods(http))
        {
            if (await method.BeginEnrollAsync(organizationId, userId, new EnrollmentContext(issuer, accountName), http.RequestAborted) is { } enrollment)
            {
                return (method, enrollment);
            }
        }

        return null;
    }

    internal static IResult EnrollmentPage(HttpContext http, string returnUrl, IAuthenticator method, AuthenticatorEnrollment? enrollment, string? error)
    {
        var csrf = NewCsrf(http);
        static string E(string value) => WebUtility.HtmlEncode(value);
        string key;
        if (enrollment is null)
        {
            key = string.Empty;
        }
        else if (enrollment.Data.TryGetValue("secret", out var secret) && enrollment.Data.TryGetValue("uri", out var uri))
        {
            key = $"""
              <p>Your organization requires two-step verification. Add this key to your authenticator app, then enter the 6-digit code it shows.</p>
              <p class="note"><strong>Key</strong><br><code>{E(string.Join(' ', Enumerable.Range(0, (secret.Length + 3) / 4).Select(i => secret.Substring(i * 4, Math.Min(4, secret.Length - i * 4)))))}</code></p>
              <p><a href="{E(uri)}">Open in your authenticator app</a></p>
              """;
        }
        else
        {
            // A method with its own data: each value is shown as the method gave it.
            key = "<p>Your organization requires two-step verification.</p>" + string.Concat(enrollment.Data.Select(d => $"<p class=\"note\"><strong>{E(d.Key)}</strong><br><code>{E(d.Value)}</code></p>"));
        }

        return Page(http, "Set up two-step verification", $"""
            {(error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{E(error)}</p>")}
            {key}
            <form method="post" action="/auth/login/enroll">
            <input type="hidden" name="csrf" value="{csrf}">
            <input type="hidden" name="return_url" value="{E(returnUrl)}">
            <input type="hidden" name="method" value="{E(method.Descriptor.MethodId)}">
            <label for="code">6-digit code</label>
            <input id="code" name="code" type="text" inputmode="numeric" autocomplete="one-time-code" maxlength="32" required autofocus>
            <button type="submit">Confirm and sign in</button>
            </form>
            """);
    }

    /// <summary>
    /// Enrol-at-login (FR-MFA-004). The challenge cookie decides who is enrolling (set only after the password succeeded); the form carries the code. Success activates the authenticator, creates the recovery codes,
    /// uses up the challenge and creates the session with <c>pwd</c>, <c>otp</c>, <c>mfa</c>; the codes are shown once, with a link to continue. The key is not shown again on a wrong code (the app already has it).
    /// </summary>
    private static async Task<IResult> SubmitEnrollment(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!http.Request.HasFormContentType || http.RequestServices.GetService(typeof(IMfaService)) is not IMfaService mfa)
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var returnUrl = form["return_url"].ToString();
        var code = form["code"].ToString().Trim();
        if (!CsrfValid(http, form["csrf"].ToString()) || !IsSafeReturnUrl(returnUrl) || code.Length > MaxCodeLength)
        {
            return Results.BadRequest();
        }

        var organizationId = current.OrganizationId.Value;
        var challenge = http.Request.Cookies[MfaCookie];
        var enrollable = EnrollableMethods(http);
        var chosen = enrollable.FirstOrDefault(m => m.Descriptor.MethodId == form["method"].ToString()) ?? (enrollable.Count > 0 ? enrollable[0] : null);
        // The challenge was issued after the password; enrolment is open only while the person has no second-step method yet.
        if (chosen is null || await mfa.ResolveLoginChallengeAsync(organizationId, challenge, http.RequestAborted) is not { } userId || (await EnrolledAsync(http, organizationId, userId)).Count > 0)
        {
            http.Response.Cookies.Delete(MfaCookie, new CookieOptions { Secure = true, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict });
            return Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl));
        }

        if (await chosen.CompleteEnrollAsync(organizationId, userId, code, http.RequestAborted) != MfaOutcome.Success)
        {
            return EnrollmentPage(http, returnUrl, chosen, enrollment: null, MfaFailure);
        }

        if (!await mfa.ConsumeLoginChallengeAsync(organizationId, challenge, http.RequestAborted))
        {
            return Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl));
        }

        var codes = await RecoveryCodesAsync(http, organizationId, userId);
        http.Response.Cookies.Delete(MfaCookie, new CookieOptions { Secure = true, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict });
        // The codes are shown first either way. With a password to replace there is no session yet, and the link leads to that step (AS-USR-40).
        var next = returnUrl;
        IReadOnlyList<string> amr = [await FirstFactorAsync(http, organizationId, userId, challenge), .. chosen.Descriptor.Amr];
        if (amr.Contains("pwd") && await ForcedPasswordPages.HoldBackAsync(http, organizationId, userId, amr))
        {
            next = ForcedPasswordPages.Path + "?return_url=" + Uri.EscapeDataString(returnUrl);
        }
        else
        {
            // The authenticator is set up either way. The codes are shown, and the link leads on: to the device step, or to the sign-in page when the session was refused.
            next = await StartSessionAsync(http, sessions, organizationId, userId, amr) switch
            {
                SessionStart.Started => returnUrl,
                SessionStart.DeviceStep => DeviceStepEndpoints.Url(returnUrl),
                _ => "/auth/login?return_url=" + Uri.EscapeDataString(returnUrl),
            };
        }

        return Page(http, "Recovery codes", $"""
            <p class="note">Save these codes somewhere safe. Each works once, and they are not shown again.</p>
            <pre>{string.Join("\n", codes.Select(WebUtility.HtmlEncode))}</pre>
            <p><a href="{WebUtility.HtmlEncode(next)}">Continue</a></p>
            """);
    }

    /// <summary>The second step. The challenge cookie decides who is being verified; the form only carries the code. Every failure shows one message.</summary>
    private static async Task<IResult> SubmitMfa(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!http.Request.HasFormContentType || http.RequestServices.GetService(typeof(IMfaService)) is not IMfaService mfa)
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var returnUrl = form["return_url"].ToString();
        var code = form["code"].ToString().Trim();
        if (!CsrfValid(http, form["csrf"].ToString()) || !IsSafeReturnUrl(returnUrl) || code.Length > MaxCodeLength)
        {
            return Results.BadRequest();
        }

        var organizationId = current.OrganizationId.Value;
        var challenge = http.Request.Cookies[MfaCookie];
        var result = await VerifySecondStepAsync(http, mfa, organizationId, challenge, code);
        switch (result.Outcome)
        {
            case MfaOutcome.Success:
                http.Response.Cookies.Delete(MfaCookie, new CookieOptions { Secure = true, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict });
                var first = await FirstFactorAsync(http, organizationId, result.UserId!.Value, challenge);
                return await CompleteAsync(http, sessions, organizationId, result.UserId!.Value, [first, .. result.Amr], returnUrl);
            case MfaOutcome.ChallengeInvalid or MfaOutcome.NotEnrolled:
                // Expired, used or missing: the password has to be entered again.
                http.Response.Cookies.Delete(MfaCookie, new CookieOptions { Secure = true, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict });
                return Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl));
            default:
                // Wrong, replayed or locked look the same.
                return Render(http, returnUrl, string.Empty, MfaFailure, mfa: true);
        }
    }

    /// <summary>A new set of recovery codes from the first method of the Recovery role that can make one; empty when there is none.</summary>
    private static async Task<IReadOnlyList<string>> RecoveryCodesAsync(HttpContext http, Guid organizationId, Guid userId)
    {
        if (http.RequestServices.GetService(typeof(IAuthenticatorRegistry)) is IAuthenticatorRegistry registry)
        {
            foreach (var method in registry.With(AuthenticatorRole.Recovery).Where(m => m.Descriptor.Ceremonies.Contains(AuthenticatorCeremony.Enroll)))
            {
                if (await method.BeginEnrollAsync(organizationId, userId, new EnrollmentContext(string.Empty, string.Empty), http.RequestAborted) is { } made && made.Data.TryGetValue("codes", out var codes))
                {
                    return codes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                }
            }
        }

        return [];
    }

    /// <summary>
    /// The methods the person may answer the second step with: those of the Secondary role first, then the Recovery role (the way back in), each strongest first (FR-MFA-008). Empty when the installation has no
    /// registry or the person has nothing enrolled.
    /// </summary>
    internal static Task<IReadOnlyList<IAuthenticator>> EnrolledAsync(HttpContext http, Guid organizationId, Guid userId) =>
        SecondStepMethods.EnrolledAsync(http.RequestServices, organizationId, userId, http.RequestAborted);

    /// <summary>
    /// Checks the one typed response against the first enrolled method that recognizes its form and, when it is right, uses the challenge up (one challenge, one sign-in). The session records the method's declared
    /// <c>amr</c>. A response no enrolled method recognizes is refused without counting against any of them. The challenge decides who is verified; the form only carries the response.
    /// </summary>
    private static async Task<LoginChallengeResult> VerifySecondStepAsync(HttpContext http, IMfaService mfa, Guid organizationId, string? challenge, string response)
    {
        var invalid = new LoginChallengeResult(MfaOutcome.ChallengeInvalid, null, []);
        if (await mfa.ResolveLoginChallengeAsync(organizationId, challenge, http.RequestAborted) is not { } userId)
        {
            return invalid;
        }

        var methods = await EnrolledAsync(http, organizationId, userId);
        if (methods.Count == 0)
        {
            return new LoginChallengeResult(MfaOutcome.NotEnrolled, null, []);
        }

        var (outcome, method) = await SecondStepMethods.VerifyAsync(methods, organizationId, userId, response, http.RequestAborted);
        if (outcome != MfaOutcome.Success || method is null)
        {
            return new LoginChallengeResult(outcome, null, []);
        }

        return await mfa.ConsumeLoginChallengeAsync(organizationId, challenge, http.RequestAborted)
            ? new LoginChallengeResult(MfaOutcome.Success, userId, method.Descriptor.Amr)
            : invalid;
    }

    internal static async Task<IResult> CompleteAsync(HttpContext http, ISessionService sessions, Guid organizationId, Guid userId, IReadOnlyList<string> amr, string returnUrl)
    {
        // Only a sign-in with the password replaces it: a provider sign-in must never be a way to set the local password.
        if (amr.Contains("pwd") && await ForcedPasswordPages.HoldBackAsync(http, organizationId, userId, amr))
        {
            return await ForcedPasswordPages.FormAsync(http, organizationId, returnUrl, error: null);
        }

        return Started(http, await StartSessionAsync(http, sessions, organizationId, userId, amr), returnUrl);
    }

    internal static IResult Started(HttpContext http, SessionStart start, string returnUrl) => start switch
    {
        SessionStart.Started => Results.Redirect(returnUrl),
        SessionStart.DeviceStep => Results.Redirect(DeviceStepEndpoints.Url(returnUrl)),
        _ => SessionLimitPage(http, returnUrl),
    };

    /// <summary>The sign-in page again, with the reason the limit gave (the person has proven who they are, so saying so does not help anyone else).</summary>
    internal static IResult SessionLimitPage(HttpContext http, string returnUrl) => Render(http, returnUrl, string.Empty, SessionLimitReached);

    /// <summary>
    /// Ends any session the browser has, asks the organization's concurrent-session limit (FR-SES-002: oldest sessions are ended and their tokens revoked, or the sign-in is refused), creates the new
    /// session and sets its cookie (no fixation, AS-AUT-11). When the limit refuses, nothing is created and the browser has no session. Where device lock applies and no device has proven itself
    /// yet, nothing is created either: the sign-in waits for the device step (FR-AUT-009).
    /// </summary>
    internal static async Task<SessionStart> StartSessionAsync(
        HttpContext http, ISessionService sessions, Guid organizationId, Guid userId, IReadOnlyList<string> amr, DeviceVerdict? proven = null)
    {
        if (http.Request.Cookies[SessionCookies.Name] is { Length: > 0 } existing)
        {
            await sessions.RevokeAsync(organizationId, existing, http.RequestAborted);
        }

        if (proven is null && http.RequestServices.GetService<IDeviceGate>() is { } gate && await gate.BeginAsync(organizationId, userId, amr, http.RequestAborted) is { } step)
        {
            DeviceStepEndpoints.SetCookie(http, step);
            return SessionStart.DeviceStep;
        }

        var admission = await sessions.AdmitAsync(organizationId, userId, http.RequestAborted);
        if (!admission.Allowed)
        {
            return SessionStart.Limit;
        }

        if (admission.Ended.Count > 0 && http.RequestServices.GetService(typeof(Synvro.Modules.Protocol.Contracts.ISessionTokenRevoker)) is Synvro.Modules.Protocol.Contracts.ISessionTokenRevoker revoker)
        {
            foreach (var ended in admission.Ended)
            {
                await revoker.RevokeForSessionAsync(organizationId, ended, http.RequestAborted);
            }
        }

        var created = await sessions.CreateOnDeviceAsync(organizationId, userId, amr, proven?.DeviceId, http.RequestAborted);
        SetSessionCookie(http, created.Token);
        // Every step has succeeded, so from now on this browser has its own count of wrong passwords for this account (AS-USR-24). Never on the password alone.
        if (http.RequestServices.GetService(typeof(IKnownBrowsers)) is IKnownBrowsers browsers)
        {
            var memory = await browsers.CompleteSignInAsync(organizationId, userId, http.Request.Cookies[BrowserCookie], http.Connection.RemoteIpAddress, http.RequestAborted);
            if (memory.Unusual)
            {
                await sessions.MarkUnusualAsync(organizationId, created.Session.SessionId, http.RequestAborted);
            }

            http.Response.Cookies.Append(BrowserCookie, memory.Cookie, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                MaxAge = IKnownBrowsers.Lifetime,
                IsEssential = true,
            });
        }

        http.Response.Cookies.Delete(CsrfCookie, new CookieOptions { Secure = true, Path = "/" });
        return SessionStart.Started;
    }

    internal static void SetSessionCookie(HttpContext http, string token) =>
        http.Response.Cookies.Append(SessionCookies.Name, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            IsEssential = true,
        });

    private static async Task<IResult> Logout(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(http.RequestAborted) : null;
        if (form is null || !CsrfValid(http, form["csrf"].ToString()))
        {
            return Results.BadRequest();
        }

        if (http.Request.Cookies[SessionCookies.Name] is { Length: > 0 } token)
        {
            // The session id is needed to end the token families created under it (AS-AUT-05); an invalid or ended session has none.
            var revoker = http.RequestServices.GetService(typeof(Synvro.Modules.Protocol.Contracts.ISessionTokenRevoker)) as Synvro.Modules.Protocol.Contracts.ISessionTokenRevoker;
            var session = revoker is null ? null : await sessions.ValidateAsync(current.OrganizationId.Value, token, http.RequestAborted);
            await sessions.RevokeAsync(current.OrganizationId.Value, token, http.RequestAborted);
            if (session is not null)
            {
                await revoker!.RevokeForSessionAsync(current.OrganizationId.Value, session.SessionId, http.RequestAborted);
            }
        }

        http.Response.Cookies.Delete(SessionCookies.Name, new CookieOptions { Secure = true, Path = "/", SameSite = SameSiteMode.Lax, HttpOnly = true });
        return Results.Redirect("/");
    }

    /// <summary>
    /// Only the authorize endpoint of this host, or its owner recovery page with nothing but a token (relative URLs), so the login can never redirect elsewhere (open redirect).
    /// </summary>
    public static bool IsSafeReturnUrl(string? url)
    {
        const string Recovery = OwnerRecoveryEndpoints.Path + "?token=";
        if (url is not null && url.StartsWith(Recovery, StringComparison.Ordinal))
        {
            return OwnerRecoveryEndpoints.IsToken(url[Recovery.Length..]);
        }

        const string UnitInvitation = UnitInvitationEndpoints.Path + "?token=";
        if (url is not null && url.StartsWith(UnitInvitation, StringComparison.Ordinal))
        {
            return OwnerRecoveryEndpoints.IsToken(url[UnitInvitation.Length..]);
        }

        const string Prefix = "/connect/authorize";
        return !string.IsNullOrEmpty(url) && url.Length <= 2048
            && url.StartsWith(Prefix, StringComparison.Ordinal)
            && (url.Length == Prefix.Length || url[Prefix.Length] == '?')
            && !url.Any(c => c is '\\' or '\r' or '\n' || char.IsControl(c));
    }

    private static bool CsrfValid(HttpContext http, string field)
    {
        var cookie = http.Request.Cookies[CsrfCookie];
        return !string.IsNullOrEmpty(cookie) && !string.IsNullOrEmpty(field)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(cookie), Encoding.UTF8.GetBytes(field));
    }

    private const string ProvidersItem = "synvro.authflows.providers";

    private static Synvro.Modules.OidcFederation.Contracts.IFederatedSignIn? Federation(HttpContext http) =>
        http.RequestServices.GetService<Synvro.Modules.OidcFederation.Contracts.IFederatedSignIn>();

    internal static async Task OfferProvidersAsync(HttpContext http, Guid organizationId)
    {
        if (Federation(http) is { } federation)
        {
            http.Items[ProvidersItem] = await federation.ProvidersAsync(organizationId, http.RequestAborted);
        }
    }

    private static string ProviderLinks(HttpContext http, string returnUrl) =>
        http.Items.TryGetValue(ProvidersItem, out var value) && value is IReadOnlyList<Synvro.Modules.OidcFederation.Contracts.FederationButton> providers
            ? string.Concat(providers.Select(p =>
                $"\n<p><a href=\"/auth/federation/{WebUtility.HtmlEncode(p.Alias)}/start?return_url={Uri.EscapeDataString(returnUrl)}\">Continue with {WebUtility.HtmlEncode(p.DisplayName)}</a></p>"))
            : string.Empty;

    /// <summary>Starts the second step of a password sign-in; a link offered with that form now waits for this challenge alone.</summary>
    private static async Task ChallengeAsync(HttpContext http, IMfaService mfa, Guid organizationId, Guid userId, string? link)
    {
        var challenge = await mfa.CreateLoginChallengeAsync(organizationId, userId, http.RequestAborted);
        SetChallengeCookie(http, challenge);
        if (link is not null && Federation(http) is { } federation)
        {
            await federation.HoldLinkAsync(organizationId, link, userId, challenge, http.RequestAborted);
        }
    }

    /// <summary>What the first step behind a completed second step was, for the session's methods: a provider (<c>fed</c>) or the password.</summary>
    private static async Task<string> FirstFactorAsync(HttpContext http, Guid organizationId, Guid userId, string? challenge) =>
        Federation(http) is { } federation && await federation.CompleteChallengeAsync(organizationId, userId, challenge, http.RequestAborted) ? "fed" : "pwd";

    private static string Token(int bytes) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static IResult Render(HttpContext http, string returnUrl, string username, string? error, bool mfa = false, string? link = null, string? notice = null)
    {
        var csrf = NewCsrf(http);
        static string E(string value) => WebUtility.HtmlEncode(value);
        var form = mfa
            ? $"""
              <form method="post" action="/auth/login/mfa">
              <input type="hidden" name="csrf" value="{csrf}">
              <input type="hidden" name="return_url" value="{E(returnUrl)}">
              <label for="code">Authentication code or recovery code</label>
              <input id="code" name="code" type="text" inputmode="text" autocomplete="one-time-code" maxlength="32" required autofocus>
              <button type="submit">Verify</button>
              </form>
              """
            : $"""
              <form method="post" action="/auth/login">
              <input type="hidden" name="csrf" value="{csrf}">
              <input type="hidden" name="return_url" value="{E(returnUrl)}">{(link is null ? string.Empty : $"\n<input type=\"hidden\" name=\"link\" value=\"{E(link)}\">")}
              <label for="username">Username or email</label>
              <input id="username" name="username" type="text" autocomplete="username" maxlength="254" required autofocus value="{E(username)}">
              <label for="password">Password</label>
              <input id="password" name="password" type="password" autocomplete="current-password" maxlength="128" required>
              <button type="submit">Sign in</button>
              </form>
              <p><a href="/auth/forgot-password">Forgot your password?</a></p>
              """ + (http.Items.TryGetValue(RegistrationOpenItem, out var open) && open is true ? "\n<p><a href=\"/auth/register\">Create an account</a></p>" : string.Empty)
                  + ProviderLinks(http, returnUrl);
        return Page(http, mfa ? "Verify your sign-in" : "Sign in", (error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{E(error)}</p>\n")
            + (notice is null ? string.Empty : $"<p class=\"note\">{E(notice)}</p>\n") + form);
    }

    /// <summary>Sets a fresh double-submit CSRF cookie and returns its value for the form.</summary>
    internal static string NewCsrf(HttpContext http)
    {
        var csrf = Token(32);
        http.Response.Cookies.Append(CsrfCookie, csrf, new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true });
        return csrf;
    }

    internal static bool HasValidCsrf(HttpContext http, string field) => CsrfValid(http, field);

    /// <summary>
    /// The shared page shell: per-request nonce CSP, no caching. <paramref name="content"/> must already be HTML-encoded by the caller. No script runs unless <paramref name="script"/> is given;
    /// it is first-party text of this assembly, never built from input (FR-AUT-009).
    /// </summary>
    internal static IResult Page(HttpContext http, string title, string content, string? script = null)
    {
        var nonce = Token(16);
        var headers = http.Response.Headers;

        // No form-action: Chrome applies it to the whole redirect chain after the POST, which ends at the client's redirect URI. All output is encoded and there is no script, so there is no injection path to abuse.
        headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'nonce-{nonce}'; {(script is null ? string.Empty : $"script-src 'nonce-{nonce}'; ")}base-uri 'none'; frame-ancestors 'none'";
        headers.CacheControl = "no-store";
        headers.Pragma = "no-cache";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{WebUtility.HtmlEncode(title)}}</title>
            <style nonce="{{nonce}}">
            *,*::before,*::after{box-sizing:border-box}
            body{font:0.9375rem/1.5 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;background:#f2f4f7;color:#101828;margin:0;display:grid;min-height:100vh;place-items:center;padding:1rem}
            main{background:#fff;padding:2rem;border:1px solid #e4e7ec;border-radius:.75rem;width:min(26rem,100%);box-shadow:0 8px 24px rgba(16,24,40,.08)}
            h1{font-size:1.375rem;margin:0 0 1rem}
            a{color:#3538cd}
            label{display:block;margin:1rem 0 .25rem;font-weight:600}
            input{width:100%;padding:.6rem .75rem;border:1px solid #667085;border-radius:.5rem;font:inherit;font-weight:400;color:inherit}
            input[type=checkbox],input[type=radio]{width:auto;margin-right:.5rem}
            input:focus-visible,button:focus-visible,a:focus-visible{outline:3px solid #3538cd;outline-offset:2px}
            button{margin-top:1.25rem;width:100%;padding:.7rem;border:1px solid #3538cd;border-radius:.5rem;background:#3538cd;color:#fff;font:inherit;font-weight:600;cursor:pointer}
            button:hover{background:#2d31a6}
            button[value=deny]{margin-top:.5rem;background:#fff;color:#101828;border-color:#667085}
            button[value=deny]:hover{background:#f2f4f7}
            .error{margin:1rem 0;padding:.6rem .75rem;background:#fef3f2;color:#b42318;border-radius:.5rem}
            .note{margin:1rem 0;padding:.6rem .75rem;background:#eef4ff;border-radius:.5rem}
            code,pre{font-family:ui-monospace,monospace;word-break:break-all;white-space:pre-wrap;background:#f2f4f7;border-radius:.25rem;padding:0 .25rem}
            pre{padding:.75rem}
            </style>
            </head>
            <body>
            <main>
            <h1>{{WebUtility.HtmlEncode(title)}}</h1>
            {{content}}
            </main>
            {{(script is null ? string.Empty : $"<script nonce=\"{nonce}\">{script}</script>")}}
            </body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8");
    }
}
