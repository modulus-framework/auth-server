using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Web;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Bearer authentication of the admin API (FR-API-002, AS-API-02). The token is validated by OpenIddict against this organization's keys and stores (so a revoked, expired, foreign or
/// forged token is 401). A valid token must carry the <c>admin</c> scope and the <c>synvro-admin</c> audience, otherwise the answer is 404 (the API does not exist for that token);
/// a client-credentials token with the admin scope acts as that client (its roles come from RBAC; it can never satisfy step-up). Permissions are not decided here: the command pipeline asks RBAC (module 013).
/// </summary>
public static class AdminBearer
{
    public const string Scope = "admin";

    public const string Audience = "synvro-admin";

    /// <summary>Private claim of a client-credentials access token with the admin scope: the id of the application, the subject of its role assignments.</summary>
    public const string ApplicationClaim = "synvro_app";

    /// <summary>Step-up window of the admin API (AS-AUT-09: 300 seconds).</summary>
    public static readonly TimeSpan StepUpMaxAge = TimeSpan.FromSeconds(300);

    /// <summary>
    /// The security baseline's limit for administrators (AS-SES-20, owner decision 2026-11-29): a person has admin access for this long after signing in, however long the sign-in
    /// session itself lasts for other applications.
    /// </summary>
    public static readonly TimeSpan SignInMaxAge = TimeSpan.FromHours(8);

    /// <summary>How much longer the sign-in of <paramref name="authTime"/> gives admin access; zero or less means not at all.</summary>
    internal static TimeSpan TimeLeft(DateTimeOffset authTime, DateTimeOffset now) => authTime + SignInMaxAge - now;

    /// <summary>The <c>auth_time</c> claim; null when absent or unreadable, which gives no admin access.</summary>
    internal static DateTimeOffset? AuthTimeOf(System.Security.Claims.ClaimsPrincipal principal) =>
        long.TryParse(principal.GetClaim(Claims.AuthenticationTime), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    public static IServiceCollection AddAdminBearer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<AccountCallerHolder>();
        services.AddScoped<IAccountCallerAccessor>(sp => sp.GetRequiredService<AccountCallerHolder>());
        services.AddScoped<AdminCallerHolder>();
        services.AddScoped<EvaluateCallerHolder>();
        services.AddScoped<IEvaluateCallerAccessor>(sp => sp.GetRequiredService<EvaluateCallerHolder>());
        services.AddScoped<IAdminCallerAccessor>(sp => sp.GetRequiredService<AdminCallerHolder>());
        services.TryAddSingleton(TimeProvider.System);
        services.RemoveAll<Synvro.BuildingBlocks.Application.Commands.IStepUpVerifier>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.IStepUpVerifier, BearerStepUpVerifier>();
        return services;
    }

    private const string Prefix = "/admin";

    private const string OriginalPath = "synvro.admin.original_path";

    private const string OriginalMethod = "synvro.admin.original_method";

    /// <summary>
    /// Before <c>UseAuthentication</c>: shows the OpenIddict server the request as a userinfo <b>GET</b>, so it extracts and validates the token. The method matters: the userinfo endpoint accepts
    /// only GET and a form POST, so PATCH, PUT, DELETE and JSON bodies would be refused as a bad request. The body is not read for a GET. Undone by <see cref="UseAdminBearer"/>.
    /// </summary>
    internal static IApplicationBuilder UseAdminBearerRewrite(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            // The account API's tokens are validated in the same way (AccountBearer).
            if ((http.Request.Path.StartsWithSegments(Prefix, StringComparison.Ordinal) || http.Request.Path.StartsWithSegments(AccountBearer.Prefix, StringComparison.Ordinal) || http.Request.Path.StartsWithSegments(EvaluateBearer.Prefix, StringComparison.Ordinal))
                && http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                http.Items[OriginalPath] = http.Request.Path;
                http.Items[OriginalMethod] = http.Request.Method;
                http.Request.Path = "/connect/userinfo";
                http.Request.Method = HttpMethods.Get;
            }

            await next(http);
        });

    /// <summary>
    /// OpenIddict answers an unusable token itself, before <see cref="UseAdminBearer"/> runs: 401 with the reason in <c>WWW-Authenticate</c> and no body. For a request of the admin API
    /// this adds the problem body the contract describes and keeps that header. Userinfo requests of applications are left as they are.
    /// </summary>
    internal static async ValueTask WriteRefusalProblemAsync(OpenIddictServerEvents.ApplyUserInfoResponseContext context)
    {
        if (context.Transaction.GetHttpRequest() is not { HttpContext: var http } || !http.Items.ContainsKey(OriginalPath) || http.Response.StatusCode != StatusCodes.Status401Unauthorized)
        {
            return;
        }

        await InvalidToken().ExecuteAsync(http);
        context.HandleRequest();
    }

    private static IResult InvalidToken() => ProblemResults.From(Error.Unauthorized("auth.invalid_token", "The bearer token is not valid."));

    /// <summary>After <c>UseAuthentication</c> (done by <c>UseProtocol</c>): authenticates every request under <c>/admin</c>.</summary>
    internal static IApplicationBuilder UseAdminBearer(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (http, next) =>
        {
            if (http.Items.Remove(OriginalPath, out var original))
            {
                http.Request.Path = (PathString)original!;
            }

            if (http.Items.Remove(OriginalMethod, out var method))
            {
                http.Request.Method = (string)method!;
            }

            if (!http.Request.Path.StartsWithSegments(Prefix, StringComparison.Ordinal))
            {
                await next(http);
                return;
            }

            if (!http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                await ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required.")).ExecuteAsync(http);
                return;
            }

            var result = await http.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            if (result.Principal is not { } principal)
            {
                await InvalidToken().ExecuteAsync(http);
                return;
            }

            AdminCaller? caller = null;
            if (principal.HasScope(Scope) && principal.HasAudience(Audience))
            {
                if (Guid.TryParse(principal.GetClaim(ApplicationClaim), out var application))
                {
                    caller = new AdminCaller(application, principal.GetCreationDate() ?? DateTimeOffset.UtcNow, [], IsClient: true);
                }
                else if (Guid.TryParse(principal.GetClaim(Claims.Subject), out var user) && AuthTimeOf(principal) is { } authTime)
                {
                    // AS-SES-20. A token issued under this rule has expired by then; this also refuses one that has not.
                    if (TimeLeft(authTime, http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow()) <= TimeSpan.Zero)
                    {
                        await InvalidToken().ExecuteAsync(http);
                        return;
                    }

                    // FR-SES-013: an admin token of a sign-in before the organization signed everyone out. Whole seconds, as the claim has no more.
                    if (http.RequestServices.GetService<Synvro.Modules.Sessions.Contracts.ISessionService>() is { } signOuts
                        && http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current is { } here
                        && await signOuts.SignedOutBeforeAsync(here.OrganizationId.Value, http.RequestAborted) is { } signedOut
                        && authTime < DateTimeOffset.FromUnixTimeSeconds(signedOut.ToUnixTimeSeconds()))
                    {
                        await InvalidToken().ExecuteAsync(http);
                        return;
                    }

                    caller = new AdminCaller(user, authTime, principal.GetClaims(Claims.AuthenticationMethodReference).ToArray());
                }
            }

            if (caller is null)
            {
                await ProblemResults.From(Error.NotFound("api.not_found", "Not found.")).ExecuteAsync(http);
                return;
            }

            // 600 requests a minute for one principal (AS-API-05) and a quota for the organization (AS-API-10), counted once the token is known to be good.
            var organization = http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current ?? throw new OrganizationContextMissingException();
            var limits = http.RequestServices.GetRequiredService<RequestLimits>();
            var decision = await limits.AdminAsync(organization.OrganizationId.Value, caller.UserId, http.RequestAborted);
            // The organization's quota (AS-API-10) comes second: a request its principal's limit refused never reaches it.
            if (decision.Allowed)
            {
                decision = await limits.AdminOrganizationAsync(organization.OrganizationId.Value, http.RequestAborted);
            }

            if (!decision.Allowed)
            {
                http.Response.Headers.RetryAfter = RequestLimits.RetryAfterSeconds(decision.RetryAfter);
                await ProblemResults.From(Error.RateLimited("rate_limit.exceeded", "Too many requests. Try again later.")).ExecuteAsync(http);
                return;
            }

            http.RequestServices.GetRequiredService<AdminCallerHolder>().Current = caller;
            await next(http);
        });
    }
}

internal sealed class AdminCallerHolder : IAdminCallerAccessor
{
    public AdminCaller? Current { get; set; }
}

/// <summary>Step-up for admin commands: the caller signed in with a second factor (<c>amr</c> has <c>mfa</c>) at most 300 seconds ago. A refresh keeps the original <c>auth_time</c>, so it never extends this.</summary>
internal sealed class BearerStepUpVerifier(IAdminCallerAccessor caller, TimeProvider time) : Synvro.BuildingBlocks.Application.Commands.IStepUpVerifier
{
    public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) =>
        Task.FromResult(caller.Current is { } c && c.Amr.Contains("mfa", StringComparer.Ordinal) && time.GetUtcNow() - c.AuthTime <= AdminBearer.StepUpMaxAge);
}
