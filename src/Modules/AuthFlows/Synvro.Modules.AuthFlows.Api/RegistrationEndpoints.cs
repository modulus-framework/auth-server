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
/// Registration and email verification pages (FR-AUT-005, FR-USR-002). Same shell, CSRF, CSP and per-address limit as the login. They exist only where the organization allows registration
/// (otherwise 404). The form gives one answer for every address and does its work after it, so neither the page nor its timing tells whether an address is known (AB-09).
/// </summary>
public static class RegistrationEndpoints
{
    public const string Accepted = "If that address can be used here, we have sent it an email with a link to finish. If you already have an account, sign in or reset your password.";

    public const string InvalidLink = "The link is invalid or has expired. Register again to get a new one.";

    public static IEndpointRouteBuilder MapRegistrationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/auth/register", ShowRegister).ExcludeFromDescription();
        endpoints.MapPost("/auth/register", SubmitRegister).ExcludeFromDescription().DisableAntiforgery().Limited();
        endpoints.MapGet("/auth/verify-email", ShowVerify).ExcludeFromDescription();
        endpoints.MapPost("/auth/verify-email", SubmitVerify).ExcludeFromDescription().DisableAntiforgery().Limited();
        return endpoints;
    }

    private static readonly Action<ILogger, string, Exception?> RequestFailed = LoggerMessage.Define<string>(LogLevel.Error, new EventId(2, "RegistrationRequestFailed"), "Registration request failed ({ExceptionType}).");

    private static async Task<bool> OpenAsync(HttpContext http, IOrganizationContextAccessor organization, IRegistrationPort registration) =>
        organization.Current is { } current && await registration.IsOpenAsync(current.OrganizationId.Value, http.RequestAborted);

    private static async Task<IResult> ShowRegister(HttpContext http, IOrganizationContextAccessor organization, IRegistrationPort registration) =>
        await OpenAsync(http, organization, registration) ? RegisterPage(http, null) : Results.NotFound();

    private static async Task<IResult> SubmitRegister(HttpContext http, IOrganizationContextAccessor organization, IRegistrationPort registration, IServiceScopeFactory scopes, ILoggerFactory logs)
    {
        if (!await OpenAsync(http, organization, registration))
        {
            return Results.NotFound();
        }

        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync(http.RequestAborted) : null;
        if (form is null || !AuthFlowsEndpoints.HasValidCsrf(http, form["csrf"].ToString()))
        {
            return Results.BadRequest();
        }

        var email = form["email"].ToString().Trim();
        var name = form["display_name"].ToString();
        // Only the shape of what was typed is judged here, which tells nothing about who exists.
        if (email.Length > PasswordResetEndpoints.MaxEmailLength || !System.Net.Mail.MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
        {
            return RegisterPage(http, "Enter a valid email address.");
        }

        if (name.Length > 200 || name.Any(char.IsControl))
        {
            return RegisterPage(http, "The name may have at most 200 characters.");
        }

        var organizationId = organization.Current!.OrganizationId.Value;
        var issuer = organization.Current.Issuer;
        var correlationId = http.RequestServices.GetRequiredService<Synvro.BuildingBlocks.Application.ICorrelationContext>().Id;
        var logger = logs.CreateLogger("Synvro.Modules.AuthFlows.Registration");
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IRegistrationPort>().RequestAsync(organizationId, issuer, email, name, correlationId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                RequestFailed(logger, ex.GetType().Name, null);
            }
        });
        return AuthFlowsEndpoints.Page(http, "Check your email", $"<p>{WebUtility.HtmlEncode(Accepted)}</p>");
    }

    private static async Task<IResult> ShowVerify(HttpContext http, IOrganizationContextAccessor organization, IRegistrationPort registration, string? token) =>
        !await OpenAsync(http, organization, registration) ? Results.NotFound()
        : string.IsNullOrEmpty(token) || token.Length > PasswordResetEndpoints.MaxTokenLength ? Results.BadRequest()
        : await VerifyPage(http, token, null);

    private static async Task<IResult> SubmitVerify(HttpContext http, IOrganizationContextAccessor organization, IRegistrationPort registration)
    {
        if (!await OpenAsync(http, organization, registration))
        {
            return Results.NotFound();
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
            return await VerifyPage(http, token, "The two passwords do not match.");
        }

        var result = await registration.CompleteAsync(organization.Current!.OrganizationId.Value, token, password, http.RequestAborted);
        if (result is { IsSuccess: true, Value: true })
        {
            return AuthFlowsEndpoints.Page(http, "Waiting for approval", "<p>Your email address is confirmed and your password is set. You can sign in once an administrator has approved your account.</p>");
        }

        if (result.IsSuccess)
        {
            return AuthFlowsEndpoints.Page(http, "Account ready", "<p>Your email address is confirmed and your password is set. Return to your application to sign in with your email address.</p>");
        }

        return result.Error.Code.StartsWith("user.password_", StringComparison.Ordinal)
            ? await VerifyPage(http, token, result.Error.Message)
            : AuthFlowsEndpoints.Page(http, "Link not valid", $"<p class=\"error\" role=\"alert\">{WebUtility.HtmlEncode(InvalidLink)}</p><p><a href=\"/auth/register\">Register</a></p>");
    }

    private static IResult RegisterPage(HttpContext http, string? error)
    {
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        return AuthFlowsEndpoints.Page(http, "Create an account", $"""
            {(error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{WebUtility.HtmlEncode(error)}</p>")}
            <p>We will send you a link to confirm your address and choose a password.</p>
            <form method="post" action="/auth/register">
            <input type="hidden" name="csrf" value="{csrf}">
            <label for="email">Email address</label>
            <input id="email" name="email" type="email" autocomplete="email" maxlength="{PasswordResetEndpoints.MaxEmailLength}" required autofocus>
            <label for="display_name">Your name (optional)</label>
            <input id="display_name" name="display_name" type="text" autocomplete="name" maxlength="200">
            <button type="submit">Send me the link</button>
            </form>
            """);
    }

    private static async Task<IResult> VerifyPage(HttpContext http, string token, string? error)
    {
        var minimum = await AuthFlowsEndpoints.PasswordMinimumAsync(http, http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current!.OrganizationId.Value);
        var csrf = AuthFlowsEndpoints.NewCsrf(http);
        return AuthFlowsEndpoints.Page(http, "Confirm your address", $"""
            {(error is null ? string.Empty : $"<p class=\"error\" role=\"alert\">{WebUtility.HtmlEncode(error)}</p>")}
            <form method="post" action="/auth/verify-email">
            <input type="hidden" name="csrf" value="{csrf}">
            <input type="hidden" name="token" value="{WebUtility.HtmlEncode(token)}">
            <label for="password">Choose a password (at least {minimum} characters)</label>
            <input id="password" name="password" type="password" autocomplete="new-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" minlength="{minimum}" required autofocus>
            <label for="confirm">Repeat the password</label>
            <input id="confirm" name="confirm" type="password" autocomplete="new-password" maxlength="{AuthFlowsEndpoints.MaxPasswordLength}" required>
            <button type="submit">Create my account</button>
            </form>
            """);
    }
}
