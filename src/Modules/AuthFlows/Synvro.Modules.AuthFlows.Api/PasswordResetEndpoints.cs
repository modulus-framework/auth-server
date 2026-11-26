using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// Forgot and reset password pages (FR-AUT-005, FR-USR-003). Same shell, CSRF and CSP as the login. The request page answers identically for every address and hands the work to the
/// background, so response time does not tell known from unknown addresses (AB-09, AS-USR-07). The reset link carries the token in the query; the page sets no referrer.
/// </summary>
public static class PasswordResetEndpoints
{
    public const int MaxEmailLength = 254;
    public const int MaxTokenLength = 128;
    public const string Accepted = "If an account exists for that address, an email with instructions is on its way.";

    public static IEndpointRouteBuilder MapPasswordResetEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/auth/forgot-password", ShowForgot).ExcludeFromDescription();
        endpoints.MapPost("/auth/forgot-password", SubmitForgot).ExcludeFromDescription().DisableAntiforgery().Limited();
        endpoints.MapGet("/auth/reset-password", ShowReset).ExcludeFromDescription();
        endpoints.MapPost("/auth/reset-password", SubmitReset).ExcludeFromDescription().DisableAntiforgery().Limited();
        return endpoints;
    }

    private static readonly Action<ILogger, string, Exception?> RequestFailed = LoggerMessage.Define<string>(LogLevel.Error, new EventId(1, "PasswordResetRequestFailed"), "Password reset request failed ({ExceptionType}).");

    private static IResult ShowForgot(HttpContext http, IOrganizationContextAccessor organization) =>
        organization.Current is null ? Results.StatusCode(StatusCodes.Status421MisdirectedRequest) : ForgotPage(http, null);

    private static async Task<IResult> SubmitForgot(HttpContext http, IOrganizationContextAccessor organization, IServiceScopeFactory scopes, ILoggerFactory logs)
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

        var email = form["email"].ToString();
        if (email.Length <= MaxEmailLength)
        {
            var organizationId = current.OrganizationId.Value;
            var issuer = current.Issuer;
            var logger = logs.CreateLogger("Synvro.Modules.AuthFlows.PasswordReset");

            // Fire and forget: known and unknown addresses return at the same moment. A failure is logged without the address; the user can simply ask again.
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IPasswordResetPort>().RequestAsync(organizationId, issuer, email, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    RequestFailed(logger, ex.GetType().Name, null);
                }
            });
        }

        return AuthFlowsEndpoints.Page(http, "Check your email", $"<p>{WebUtility.HtmlEncode(Accepted)}</p>");
    }

    private static async Task<IResult> ShowReset(HttpContext http, IOrganizationContextAccessor organization, string? token) =>
        organization.Current is null ? Results.StatusCode(StatusCodes.Status421MisdirectedRequest)
        : string.IsNullOrEmpty(token) || token.Length > MaxTokenLength ? Results.BadRequest()
        : await ResetPage(http, token, null);

    private static async Task<IResult> SubmitReset(HttpContext http, IOrganizationContextAccessor organization, IPasswordResetPort reset)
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
        if (token.Length is 0 or > MaxTokenLength || password.Length > AuthFlowsEndpoints.MaxPasswordLength)
        {
            return Results.BadRequest();
        }

        if (!string.Equals(password, form["confirm"].ToString(), StringComparison.Ordinal))
        {
            return await ResetPage(http, token, "The two passwords do not match.");
        }

        var result = await reset.CompleteAsync(current.OrganizationId.Value, token, password, http.RequestAborted);
        if (result.IsSuccess)
        {
            return AuthFlowsEndpoints.Page(http, "Password changed", "<p>Your password has been changed and you were signed out everywhere. Return to your application to sign in again.</p>");
        }

        // Only the policy messages are safe and useful to show; every token problem is the same answer.
        return result.Error.Code.StartsWith("user.password_", StringComparison.Ordinal)
            ? await ResetPage(http, token, result.Error.Message)
            : AuthFlowsEndpoints.Page(http, "Link not valid", "<p class=\"error\" role=\"alert\">The reset link is invalid or has expired. Request a new one.</p><p><a href=\"/auth/forgot-password\">Request a new link</a></p>");
    }

    private static IResult ForgotPage(HttpContext http, string? error)
    {
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        return AuthFlowsEndpoints.Page(http, "Reset your password", $"""
            {(error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{WebUtility.HtmlEncode(error)}</p>")}
            <form method="post" action="/auth/forgot-password">
            <input type="hidden" name="csrf" value="{csrf}">
            <label for="email">Email address</label>
            <input id="email" name="email" type="email" autocomplete="email" maxlength="{MaxEmailLength}" required autofocus>
            <button type="submit">Send reset link</button>
            </form>
            """);
    }

    private static async Task<IResult> ResetPage(HttpContext http, string token, string? error)
    {
        var minimum = await AuthFlowsEndpoints.PasswordMinimumAsync(http, http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current!.OrganizationId.Value);
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        return AuthFlowsEndpoints.Page(http, "Choose a new password", $"""
            {(error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{WebUtility.HtmlEncode(error)}</p>")}
            <form method="post" action="/auth/reset-password">
            <input type="hidden" name="csrf" value="{csrf}">
            <input type="hidden" name="token" value="{WebUtility.HtmlEncode(token)}">
            <label for="password">New password (at least {minimum} characters)</label>
            <input id="password" name="password" type="password" autocomplete="new-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" minlength="{minimum}" required autofocus>
            <label for="confirm">Repeat the new password</label>
            <input id="confirm" name="confirm" type="password" autocomplete="new-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" required>
            <button type="submit">Change password</button>
            </form>
            """);
    }
}
