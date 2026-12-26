using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>What became of a completed authentication.</summary>
internal enum SessionStart
{
    Started,
    Limit,
    DeviceStep,
}

/// <summary>
/// <c>/auth/device</c> (FR-AUT-009, FR-SES-007): after the password and the second step, the browser proves it holds the key of an approved device, or registers one. The pending sign-in is named
/// by a cookie; no session exists until the device step allows it.
/// </summary>
internal static class DeviceStepEndpoints
{
    public const string Path = "/auth/device";
    private const string Cookie = "__Host-synvro-device-step";

    /// <summary>The generic refusal (AS-SES-09).</summary>
    public const string NotAuthorized = "This device is not authorized to sign in (device_not_authorized). Ask your administrator.";

    public const string Waiting = "This device is registered and waiting for approval. Sign in again once your administrator has approved it.";

    public static void MapDeviceStepEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, Show).ExcludeFromDescription();
        endpoints.MapPost(Path, Answer).ExcludeFromDescription().DisableAntiforgery();
    }

    public static string Url(string returnUrl) => Path + "?return_url=" + Uri.EscapeDataString(returnUrl);

    // Lax, not Strict: after a sign-in with a provider the browser arrives here at the end of a redirect chain that began on another site. The form is protected by its own token.
    public static void SetCookie(HttpContext http, string token) =>
        http.Response.Cookies.Append(Cookie, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = TimeSpan.FromMinutes(5),
            IsEssential = true,
        });

    private static async Task<IResult> Show(HttpContext http, IOrganizationContextAccessor organization, string? return_url)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!AuthFlowsEndpoints.IsSafeReturnUrl(return_url))
        {
            return Results.BadRequest();
        }

        return await FormAsync(http, current, return_url!, offer: false, error: null);
    }

    private static async Task<IResult> Answer(HttpContext http, IOrganizationContextAccessor organization, ISessionService sessions)
    {
        if (organization.Current is not { } current)
        {
            return Results.StatusCode(StatusCodes.Status421MisdirectedRequest);
        }

        if (!http.Request.HasFormContentType || http.RequestServices.GetService<IDeviceGate>() is not { } gate)
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var returnUrl = form["return_url"].ToString();
        if (!AuthFlowsEndpoints.HasValidCsrf(http, form["csrf"].ToString()) || !AuthFlowsEndpoints.IsSafeReturnUrl(returnUrl) || form.Any(f => f.Value.ToString().Length > 2048))
        {
            return Results.BadRequest();
        }

        string? Field(string name) => form[name].ToString() is { Length: > 0 } value ? value : null;
        var answer = new DeviceAnswer(
            Field("step") ?? Field("go") ?? string.Empty,
            Field("x") is { } x && Field("y") is { } y ? new DevicePublicKey("EC", "P-256", x, y) : null,
            Field("signin_nonce"),
            Guid.TryParse(Field("enroll_id"), out var challenge) ? challenge : Guid.Empty,
            Field("enroll_nonce"),
            Field("signature"),
            Field("label"),
            Field("code"));
        var verdict = await gate.AnswerAsync(current.OrganizationId.Value, http.Request.Cookies[Cookie], current.Issuer.AbsoluteUri, answer, http.RequestAborted);
        switch (verdict.Outcome)
        {
            case DeviceOutcome.Allowed:
                http.Response.Cookies.Delete(Cookie, new CookieOptions { Secure = true, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Lax });
                return AuthFlowsEndpoints.Started(http, await AuthFlowsEndpoints.StartSessionAsync(http, sessions, current.OrganizationId.Value, verdict.UserId, verdict.Amr!, verdict), returnUrl);
            case DeviceOutcome.EnrollmentRequired:
                return await FormAsync(http, current, returnUrl, offer: true, error: null);
            case DeviceOutcome.Retry:
                return await FormAsync(http, current, returnUrl, offer: answer.Step == "enroll", error: verdict.Error ?? "The device could not be checked. Try again.");
            case DeviceOutcome.Waiting:
                return Message(http, returnUrl, Waiting);
            case DeviceOutcome.Denied:
                return Message(http, returnUrl, NotAuthorized);
            default:
                return Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl));
        }
    }

    private static IResult Message(HttpContext http, string returnUrl, string message) => AuthFlowsEndpoints.Page(http, "Device check", $"""
        <p class="error" role="alert">{WebUtility.HtmlEncode(message)}</p>
        <p><a href="/auth/login?return_url={Uri.EscapeDataString(returnUrl)}">Back to sign in</a></p>
        """);

    private static async Task<IResult> FormAsync(HttpContext http, IOrganizationContext current, string returnUrl, bool offer, string? error)
    {
        var gate = http.RequestServices.GetService<IDeviceGate>();
        if (gate is null || await gate.PageAsync(current.OrganizationId.Value, http.Request.Cookies[Cookie], current.Issuer.AbsoluteUri, http.RequestAborted) is not { } page)
        {
            return Results.Redirect("/auth/login?return_url=" + Uri.EscapeDataString(returnUrl));
        }

        static string E(string value) => WebUtility.HtmlEncode(value);
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        var goOn = page.Enforced ? string.Empty : "\n<button type=\"submit\" name=\"go\" value=\"continue\" formnovalidate>Continue without registering</button>";
        return AuthFlowsEndpoints.Page(
            http,
            "Device check",
            (error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{E(error)}</p>\n") + $"""
            <p class="note" id="checking">Checking this device.</p>
            <noscript><p class="error">This organization checks the device you sign in from, which needs JavaScript.</p></noscript>
            <form id="device" method="post" action="{Path}" data-user="{page.UserId}" data-offer="{(offer ? "new" : "key")}" data-signin="{E(page.SignInMessage)}" data-enroll="{E(page.EnrollmentMessage)}">
            <input type="hidden" name="csrf" value="{csrf}">
            <input type="hidden" name="return_url" value="{E(returnUrl)}">
            <input type="hidden" name="signin_nonce" value="{E(page.SignInNonce)}">
            <input type="hidden" name="enroll_id" value="{page.Enrollment.Id}">
            <input type="hidden" name="enroll_nonce" value="{E(page.Enrollment.Nonce)}">
            <input type="hidden" name="step" value="">
            <input type="hidden" name="x" value="">
            <input type="hidden" name="y" value="">
            <input type="hidden" name="signature" value="">
            <div id="register" hidden>
            <p class="note">This browser is not registered as your device. Register it to ask for approval.</p>
            <label for="label">Name of this device</label>
            <input id="label" name="label" type="text" maxlength="100" value="My browser">
            <label for="code">{(page.ApprovalMode == "enrollment-code" ? "Enrollment code (required here)" : "Enrollment code from your administrator (optional)")}</label>
            <input id="code" name="code" type="text" maxlength="24" autocomplete="one-time-code" spellcheck="false">
            <button type="button" id="enroll">Register this device</button>
            </div>{goOn}
            </form>
            """,
            Script);
    }

    // The private key is made non-exportable and stays in this browser's IndexedDB, one per person. Line breaks in data attributes survive as they are.
    private const string Script = """
        (async () => {
          const form = document.getElementById('device');
          const note = document.getElementById('checking');
          const b64 = buffer => btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
          const done = request => new Promise((ok, no) => { request.onsuccess = () => ok(request.result); request.onerror = () => no(request.error); });
          const open = () => { const request = indexedDB.open('synvro-device', 1); request.onupgradeneeded = () => request.result.createObjectStore('keys'); return done(request); };
          const send = async (step, pair, message) => {
            const jwk = await crypto.subtle.exportKey('jwk', pair.publicKey);
            form.elements.step.value = step;
            form.elements.x.value = jwk.x;
            form.elements.y.value = jwk.y;
            form.elements.signature.value = b64(await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, pair.privateKey, new TextEncoder().encode(message)));
            form.submit();
          };
          try {
            const db = await open();
            const user = form.dataset.user;
            const held = await done(db.transaction('keys').objectStore('keys').get(user));
            if (held && form.dataset.offer === 'key') {
              await send('prove', held, form.dataset.signin);
              return;
            }
            note.hidden = true;
            document.getElementById('register').hidden = false;
            document.getElementById('enroll').addEventListener('click', async () => {
              const pair = await crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign', 'verify']);
              await done(db.transaction('keys', 'readwrite').objectStore('keys').put(pair, user));
              await send('enroll', pair, form.dataset.enroll);
            });
          } catch {
            note.textContent = 'This browser cannot keep a device key.';
          }
        })();
        """;
}
