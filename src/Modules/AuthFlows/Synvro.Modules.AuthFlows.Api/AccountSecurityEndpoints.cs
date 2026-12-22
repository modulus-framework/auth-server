using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// The signed-in user's own security page (FR-MFA-001, FR-MFA-003): set up an authenticator app, confirm it with a code, and get new recovery codes. The user is the one of the SSO session;
/// no id is ever taken from the request. While an authenticator is active, only a session that went through the second step may change anything here, so a stolen password
/// session cannot replace the recovery codes. Same page shell as the login (nonce CSP, no script, never cached, CSRF double submit).
/// </summary>
internal static class AccountSecurityEndpoints
{
    public static IEndpointRouteBuilder MapAccountSecurityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/auth/account/security", Show).ExcludeFromDescription();
        endpoints.MapPost("/auth/account/security/enroll", Enroll).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/account/security/confirm", Confirm).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/account/security/remove", Remove).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/account/security/recovery-codes", Regenerate).ExcludeFromDescription().DisableAntiforgery();
        endpoints.MapPost("/auth/account/security/password", ChangePassword).ExcludeFromDescription().DisableAntiforgery().Limited();
        return endpoints;
    }

    private sealed record Caller(Guid OrganizationId, string Slug, SessionInfo Session, IMfaService Mfa);

    /// <summary>The caller, or the result to return instead (no organization: 421; no valid session: 401; module 010 not installed: 404).</summary>
    private static async Task<(Caller? Caller, IResult? Failure)> RequireAsync(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return (null, Results.StatusCode(StatusCodes.Status421MisdirectedRequest));
        }

        if (http.RequestServices.GetService(typeof(IMfaService)) is not IMfaService mfa)
        {
            return (null, Results.NotFound());
        }

        var session = await sessions.ValidateAsync(current.OrganizationId.Value, http.Request.Cookies[SessionCookies.Name], http.RequestAborted);
        if (session is null)
        {
            return (null, Message(http, "Sign in required", "Sign in through an application first, then come back to this page.", StatusCodes.Status401Unauthorized));
        }

        return (new Caller(current.OrganizationId.Value, current.Slug, session, mfa), null);
    }

    private static async Task<IResult> Show(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        var (caller, failure) = await RequireAsync(http, organization, sessions);
        return caller is null ? failure! : await OverviewAsync(http, caller, null);
    }

    private static async Task<IResult> Enroll(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions, IUserProfileReader profiles)
    {
        var (caller, failure) = await RequireAsync(http, organization, sessions);
        if (caller is null)
        {
            return failure!;
        }

        if (!await ValidPostAsync(http))
        {
            return Results.BadRequest();
        }

        var profile = await profiles.FindAsync(caller.OrganizationId, caller.Session.UserId, http.RequestAborted);
        if (profile is null)
        {
            return Results.Forbid();
        }

        var enrollment = await caller.Mfa.BeginTotpEnrollmentAsync(caller.OrganizationId, caller.Session.UserId, caller.Slug, profile.Username, http.RequestAborted);
        if (enrollment is null)
        {
            return await OverviewAsync(http, caller, "An authenticator is already set up.");
        }

        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        // The secret is shown here and never again (AS-MFA-01). The otpauth link opens the authenticator app on a phone; a QR code needs a library that is not on the approved list yet.
        return AuthFlowsEndpoints.Page(http, "Set up an authenticator", $"""
            <p>Add this key to your authenticator app, then enter the 6-digit code it shows.</p>
            <p class="note"><strong>Key</strong><br><code>{E(Spaced(enrollment.Secret))}</code></p>
            <p><a href="{E(enrollment.OtpAuthUri)}">Open in your authenticator app</a></p>
            {ConfirmForm(csrf)}
            """);
    }

    private static async Task<IResult> Confirm(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        var (caller, failure) = await RequireAsync(http, organization, sessions);
        if (caller is null)
        {
            return failure!;
        }

        var form = await FormAsync(http);
        if (form is null)
        {
            return Results.BadRequest();
        }

        var code = form["code"].ToString().Trim();
        if (code.Length > AuthFlowsEndpoints.MaxCodeLength)
        {
            return Results.BadRequest();
        }

        var outcome = await caller.Mfa.ConfirmTotpEnrollmentAsync(caller.OrganizationId, caller.Session.UserId, code, http.RequestAborted);
        if (outcome != MfaOutcome.Success)
        {
            // The key is not shown again; the app already has it. Wrong, replayed and locked codes look the same.
            var retry = AuthFlowsEndpoints.NewCsrf(http);
            return AuthFlowsEndpoints.Page(http, "Set up an authenticator", $"""
                <p class="error" role="alert">The code is incorrect or has expired.</p>
                {ConfirmForm(retry)}
                <form method="post" action="/auth/account/security/enroll"><input type="hidden" name="csrf" value="{retry}"><button type="submit">Start again with a new key</button></form>
                """);
        }

        // Active now: the recovery codes are created at once so the user is never left with only the app.
        var codes = await caller.Mfa.RegenerateRecoveryCodesAsync(caller.OrganizationId, caller.Session.UserId, http.RequestAborted);
        return CodesPage(http, codes ?? []);
    }

    private static async Task<IResult> Regenerate(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        var (caller, failure) = await RequireAsync(http, organization, sessions);
        if (caller is null)
        {
            return failure!;
        }

        if (!await ValidPostAsync(http))
        {
            return Results.BadRequest();
        }

        // Changing the recovery codes needs a session that passed the second step.
        if (!caller.Session.Amr.Contains("mfa"))
        {
            return await OverviewAsync(http, caller, "Sign in again with your authenticator to change recovery codes.");
        }

        var codes = await caller.Mfa.RegenerateRecoveryCodesAsync(caller.OrganizationId, caller.Session.UserId, http.RequestAborted);
        return codes is null ? await OverviewAsync(http, caller, "Set up an authenticator first.") : CodesPage(http, codes);
    }

    private static async Task<IResult> Remove(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        var (caller, failure) = await RequireAsync(http, organization, sessions);
        if (caller is null)
        {
            return failure!;
        }

        var form = await FormAsync(http);
        var code = form?["code"].ToString().Trim();
        if (form is null || code!.Length > AuthFlowsEndpoints.MaxCodeLength)
        {
            return Results.BadRequest();
        }

        // Re-authentication (AS-MFA-06): the session went through the second step, and a current code is presented now.
        if (!caller.Session.Amr.Contains("mfa"))
        {
            return await OverviewAsync(http, caller, "Sign in again with your authenticator to remove it.");
        }

        return await caller.Mfa.RemoveTotpAsync(caller.OrganizationId, caller.Session.UserId, code, http.RequestAborted) switch
        {
            MfaOutcome.Success => await OverviewAsync(http, caller, "The authenticator was removed."),
            MfaOutcome.NotEnrolled => await OverviewAsync(http, caller, null),
            _ => await OverviewAsync(http, caller, "The code is incorrect or has expired."),
        };
    }

    /// <summary>FR-USR-003: the user changes their own password. This session stays, under a new cookie value; every other one ends.</summary>
    private static async Task<IResult> ChangePassword(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        var (caller, failure) = await RequireAsync(http, organization, sessions);
        if (caller is null)
        {
            return failure!;
        }

        var form = await FormAsync(http);
        var current = form?["current"].ToString();
        var password = form?["password"].ToString();
        if (form is null || current!.Length > AuthFlowsEndpoints.MaxPasswordLength || password!.Length > AuthFlowsEndpoints.MaxPasswordLength)
        {
            return Results.BadRequest();
        }

        if (http.RequestServices.GetService(typeof(IPasswordChangePort)) is not IPasswordChangePort passwords
            || http.RequestServices.GetService(typeof(ISessionRotation)) is not ISessionRotation rotation)
        {
            return Results.NotFound();
        }

        if (!string.Equals(password, form["confirm"].ToString(), StringComparison.Ordinal))
        {
            return await OverviewAsync(http, caller, "The two new passwords do not match.");
        }

        // A user with an authenticator proves more than the password they are about to replace (AS-USR-38).
        if (!caller.Session.Amr.Contains("mfa") && (await SecondStepMethods.EnrolledAsync(http.RequestServices, caller.OrganizationId, caller.Session.UserId, http.RequestAborted)).Count > 0)
        {
            return await OverviewAsync(http, caller, "Sign in again with your authenticator to change your password.");
        }

        var result = await passwords.ChangeAsync(
            caller.OrganizationId, caller.Session.UserId, caller.Session.SessionId, current, password, http.Request.Cookies[AuthFlowsEndpoints.BrowserCookie], http.RequestAborted);
        if (result.IsFailure)
        {
            return await OverviewAsync(http, caller, result.Error.Message);
        }

        // The password is saved: a new cookie value, so that a copy of the old one is worth nothing.
        if (await rotation.RotateAsync(caller.OrganizationId, caller.Session.SessionId, CancellationToken.None) is not { } token)
        {
            return Message(http, "Password changed", "Your password was changed. This session has ended: sign in through an application again.", StatusCodes.Status200OK);
        }

        AuthFlowsEndpoints.SetSessionCookie(http, token);
        return await OverviewAsync(http, caller, null, "Your password was changed. You are signed out everywhere else.");
    }

    private static async Task<string> PasswordFormAsync(HttpContext http, Caller caller, string csrf)
    {
        if (http.RequestServices.GetService(typeof(IPasswordChangePort)) is null)
        {
            return string.Empty;
        }

        var minimum = await AuthFlowsEndpoints.PasswordMinimumAsync(http, caller.OrganizationId);
        return $"""
            <form method="post" action="/auth/account/security/password">
            <input type="hidden" name="csrf" value="{csrf}">
            <label for="current">Current password</label>
            <input id="current" name="current" type="password" autocomplete="current-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" required>
            <label for="password">New password (at least {minimum} characters)</label>
            <input id="password" name="password" type="password" autocomplete="new-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" minlength="{minimum}" required>
            <label for="confirm">Repeat the new password</label>
            <input id="confirm" name="confirm" type="password" autocomplete="new-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" required>
            <button type="submit">Change password</button>
            </form>
            """;
    }

    private static async Task<IResult> OverviewAsync(HttpContext http, Caller caller, string? error, string? done = null)
    {
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        var active = await caller.Mfa.HasActiveTotpAsync(caller.OrganizationId, caller.Session.UserId, http.RequestAborted);
        var banner = error is not null ? $"<p class=\"error\" role=\"alert\">{E(error)}</p>"
            : done is not null ? $"<p class=\"note\" role=\"status\">{E(done)}</p>"
            : string.Empty;
        var passwordForm = await PasswordFormAsync(http, caller, csrf);
        if (!active)
        {
            return AuthFlowsEndpoints.Page(http, "Account security", $"""
                {banner}
                <p>Two-step verification is <strong>off</strong>. An authenticator app adds a second step to your sign-in.</p>
                <form method="post" action="/auth/account/security/enroll"><input type="hidden" name="csrf" value="{csrf}"><button type="submit">Set up an authenticator</button></form>
                {passwordForm}
                """);
        }

        var remaining = await caller.Mfa.RemainingRecoveryCodesAsync(caller.OrganizationId, caller.Session.UserId, http.RequestAborted);
        return AuthFlowsEndpoints.Page(http, "Account security", $"""
            {banner}
            <p>Two-step verification is <strong>on</strong>. You have {remaining} unused recovery codes.</p>
            <form method="post" action="/auth/account/security/recovery-codes"><input type="hidden" name="csrf" value="{csrf}"><button type="submit">Get new recovery codes</button></form>
            <p>New codes replace all the old ones.</p>
            <form method="post" action="/auth/account/security/remove">
            <input type="hidden" name="csrf" value="{csrf}">
            <label for="remove-code">To remove the authenticator, enter a current code or a recovery code</label>
            <input id="remove-code" name="code" type="text" autocomplete="one-time-code" maxlength="32" required>
            <button type="submit">Remove authenticator</button>
            </form>
            {passwordForm}
            """);
    }

    private static IResult CodesPage(HttpContext http, IReadOnlyList<string> codes) =>
        AuthFlowsEndpoints.Page(http, "Recovery codes", $"""
            <p class="note">Save these codes somewhere safe. Each works once, and they are not shown again.</p>
            <pre>{string.Join("\n", codes.Select(E))}</pre>
            """);

    private static string ConfirmForm(string csrf) => $"""
        <form method="post" action="/auth/account/security/confirm">
        <input type="hidden" name="csrf" value="{csrf}">
        <label for="code">6-digit code</label>
        <input id="code" name="code" type="text" inputmode="numeric" autocomplete="one-time-code" maxlength="32" required autofocus>
        <button type="submit">Confirm</button>
        </form>
        """;

    private static async Task<Microsoft.AspNetCore.Http.IFormCollection?> FormAsync(HttpContext http)
    {
        if (!http.Request.HasFormContentType)
        {
            return null;
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        return AuthFlowsEndpoints.HasValidCsrf(http, form["csrf"].ToString()) ? form : null;
    }

    private static async Task<bool> ValidPostAsync(HttpContext http) => await FormAsync(http) is not null;

    private static IResult Message(HttpContext http, string title, string text, int status)
    {
        var page = AuthFlowsEndpoints.Page(http, title, $"<p>{E(text)}</p>");
        http.Response.StatusCode = status;
        return page;
    }

    private static string Spaced(string secret) => string.Join(' ', Enumerable.Range(0, (secret.Length + 3) / 4).Select(i => secret.Substring(i * 4, Math.Min(4, secret.Length - i * 4))));

    private static string E(string value) => WebUtility.HtmlEncode(value);
}
