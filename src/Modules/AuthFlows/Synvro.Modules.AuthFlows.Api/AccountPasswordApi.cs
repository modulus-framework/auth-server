using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.BuildingBlocks.Web.RateLimiting;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>Body of <c>changePassword</c>. It names no user and no organization: both come from the token and the host.</summary>
public sealed record AccountPasswordRequest(string? CurrentPassword, string? NewPassword);

/// <summary>
/// <c>POST /account/v1/password:change</c> (FR-USR-003, AS-USR-46), for the Account Portal's backend. The caller is who the account bearer says; the change itself is the one the account
/// page makes. No browser is presented, so wrong passwords count against the account.
/// </summary>
internal static class AccountPasswordApi
{
    /// <summary>The sign-in pages' numbers, counted per organization and user: one backend calls for many people, so an address would make them share (owner decision 2026-12-01).</summary>
    private static readonly RateRule[] Limit = [new(10, TimeSpan.FromMinutes(1)), new(30, TimeSpan.FromMinutes(10))];

    public static void MapAccountPasswordApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/account/v1/password:change", Change).Produces(StatusCodes.Status204NoContent).ExcludeFromDescription();

    private static async Task<IResult> Change(HttpContext http, AccountPasswordRequest? body, IOrganizationContextAccessor organization)
    {
        // The account bearer runs before this endpoint and answers itself when there is no caller; without it, nobody is one.
        if (http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is not { } caller || organization.Current is not { } current)
        {
            return ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required."));
        }

        var organizationId = current.OrganizationId.Value;
        var decision = await http.RequestServices.GetRequiredService<SharedRateLimiter>()
            .AcquireAsync($"r:{organizationId}:rl:account-password:{caller.UserId:N}", Limit, http.RequestAborted);
        if (!decision.Allowed)
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(decision.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return ProblemResults.From(Error.RateLimited("rate_limit.exceeded", "Too many requests. Try again later."));
        }

        // As on the page: with an authenticator, the password alone is not proof enough to replace it.
        if (!caller.Amr.Contains("mfa") && (await SecondStepMethods.EnrolledAsync(http.RequestServices, organizationId, caller.UserId, http.RequestAborted)).Count > 0)
        {
            return ProblemResults.From(Error.Forbidden("account.second_step_required", "Sign in again with your authenticator to change your password."));
        }

        var result = await http.RequestServices.GetRequiredService<IPasswordChangePort>()
            .ChangeAsync(organizationId, caller.UserId, caller.SessionId, body?.CurrentPassword, body?.NewPassword, browser: null, http.RequestAborted);
        return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
    }
}
