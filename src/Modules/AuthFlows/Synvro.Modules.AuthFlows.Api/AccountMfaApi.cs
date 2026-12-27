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

/// <summary>Body of <c>confirmTotp</c> and <c>removeTotp</c>: the code the authenticator shows now (or an unused recovery code, for removal).</summary>
public sealed record AccountCodeRequest(string? Code);

/// <summary>
/// <c>/account/v1/mfa</c> (FR-MFA-001, FR-MFA-003, FR-MFA-004), for the Account Portal's backend: the caller manages their own authenticator, never anyone's else. The rules are the account page's:
/// changing or removing an authenticator needs a session that passed the second step, and removal also needs a current code. The key and the recovery codes are in the response that creates them and nowhere else.
/// </summary>
internal static class AccountMfaApi
{
    private static readonly RateRule[] Limit = [new(10, TimeSpan.FromMinutes(1)), new(30, TimeSpan.FromMinutes(10))];

    public static void MapAccountMfaApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/account/v1/mfa", (Delegate)Status).Produces<MfaStatusResponse>().ExcludeFromDescription();
        endpoints.MapPost("/account/v1/mfa/totp:begin", (Delegate)Begin).Produces<TotpEnrollmentResponse>().ExcludeFromDescription();
        endpoints.MapPost("/account/v1/mfa/totp:confirm", (Delegate)Confirm).Produces(StatusCodes.Status204NoContent).ExcludeFromDescription();
        endpoints.MapPost("/account/v1/mfa/totp:activate", (Delegate)Activate).Produces<RecoveryCodesResponse>().ExcludeFromDescription();
        endpoints.MapDelete("/account/v1/mfa/totp", (Delegate)Remove).Produces(StatusCodes.Status204NoContent).ExcludeFromDescription();
        endpoints.MapPost("/account/v1/mfa/recovery-codes:regenerate", (Delegate)Regenerate).Produces<RecoveryCodesResponse>().ExcludeFromDescription();
    }

    private sealed record Who(AccountCaller Caller, Guid Organization, string Slug, IMfaService Mfa);

    private static IResult Unauthenticated() => ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required."));

    private static async Task<(Who? Who, IResult? Failure)> RequireAsync(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is not { } caller || organization.Current is not { } current)
        {
            return (null, Unauthenticated());
        }

        if (http.RequestServices.GetService<IMfaService>() is not { } mfa)
        {
            return (null, Results.NotFound());
        }

        var decision = await http.RequestServices.GetRequiredService<SharedRateLimiter>()
            .AcquireAsync($"r:{current.OrganizationId.Value}:rl:account-mfa:{caller.UserId:N}", Limit, http.RequestAborted);
        if (!decision.Allowed)
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(decision.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return (null, ProblemResults.From(Error.RateLimited("rate_limit.exceeded", "Too many requests. Try again later.")));
        }

        return (new Who(caller, current.OrganizationId.Value, current.Slug, mfa), null);
    }

    private static IResult SecondStepRequired() =>
        ProblemResults.From(Error.Forbidden("account.second_step_required", "Sign in again with your authenticator to do this."));

    private static async Task<IResult> Status(HttpContext http, IOrganizationContextAccessor organization)
    {
        var (who, failure) = await RequireAsync(http, organization);
        if (who is null)
        {
            return failure!;
        }

        var enabled = await who.Mfa.HasActiveTotpAsync(who.Organization, who.Caller.UserId, http.RequestAborted);
        var remaining = enabled ? await who.Mfa.RemainingRecoveryCodesAsync(who.Organization, who.Caller.UserId, http.RequestAborted) : 0;
        var methods = (await SecondStepMethods.EnrolledAsync(http.RequestServices, who.Organization, who.Caller.UserId, http.RequestAborted))
            .Select(m => new SecondStepMethodItem(m.Descriptor.MethodId, m.Descriptor.Roles.Contains(Synvro.Modules.MfaTotp.Contracts.AuthenticatorRole.Secondary) ? "secondary" : "recovery"))
            .ToList();
        return Results.Ok(new MfaStatusResponse(enabled, remaining, who.Caller.Amr.Contains("mfa"), methods));
    }

    private static async Task<IResult> Begin(HttpContext http, IOrganizationContextAccessor organization)
    {
        var (who, failure) = await RequireAsync(http, organization);
        if (who is null)
        {
            return failure!;
        }

        var profile = await http.RequestServices.GetRequiredService<IUserProfileReader>().FindAsync(who.Organization, who.Caller.UserId, http.RequestAborted);
        if (profile is null)
        {
            return Unauthenticated();
        }

        var enrollment = await who.Mfa.BeginTotpEnrollmentAsync(who.Organization, who.Caller.UserId, who.Slug, profile.Username, http.RequestAborted);
        return enrollment is null
            ? ProblemResults.From(Error.Conflict("mfa.already_enrolled", "An authenticator is already set up. Remove it first."))
            : Results.Ok(new TotpEnrollmentResponse(enrollment.Secret, enrollment.OtpAuthUri));
    }

    private static IResult CodeInvalid() => ProblemResults.From(Error.Validation("mfa.code_invalid", "The code is incorrect or has expired."));

    /// <summary>Confirms the pending authenticator with the code. Wrong, replayed and locked codes look the same.</summary>
    private static async Task<(Who? Who, IResult? Failure)> ConfirmedAsync(HttpContext http, AccountCodeRequest? body, IOrganizationContextAccessor organization)
    {
        var (who, failure) = await RequireAsync(http, organization);
        if (who is null)
        {
            return (null, failure);
        }

        var code = body?.Code?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > 32
            || await who.Mfa.ConfirmTotpEnrollmentAsync(who.Organization, who.Caller.UserId, code, http.RequestAborted) != MfaOutcome.Success)
        {
            return (null, CodeInvalid());
        }

        return (who, null);
    }

    private static async Task<IResult> Confirm(HttpContext http, AccountCodeRequest? body, IOrganizationContextAccessor organization)
    {
        var (who, failure) = await ConfirmedAsync(http, body, organization);
        return who is null ? failure! : Results.NoContent();
    }

    /// <summary>Confirms and, in the same call, makes the first recovery codes, so the person is never left with only the app.</summary>
    private static async Task<IResult> Activate(HttpContext http, AccountCodeRequest? body, IOrganizationContextAccessor organization)
    {
        var (who, failure) = await ConfirmedAsync(http, body, organization);
        if (who is null)
        {
            return failure!;
        }

        var codes = await who.Mfa.RegenerateRecoveryCodesAsync(who.Organization, who.Caller.UserId, http.RequestAborted);
        return Results.Ok(new RecoveryCodesResponse(codes ?? [], DateTimeOffset.UtcNow));
    }

    private static async Task<IResult> Regenerate(HttpContext http, IOrganizationContextAccessor organization)
    {
        var (who, failure) = await RequireAsync(http, organization);
        if (who is null)
        {
            return failure!;
        }

        if (!who.Caller.Amr.Contains("mfa"))
        {
            return SecondStepRequired();
        }

        var codes = await who.Mfa.RegenerateRecoveryCodesAsync(who.Organization, who.Caller.UserId, http.RequestAborted);
        return codes is null
            ? ProblemResults.From(Error.Conflict("mfa.not_enrolled", "Set up an authenticator first."))
            : Results.Ok(new RecoveryCodesResponse(codes, DateTimeOffset.UtcNow));
    }

    private static async Task<IResult> Remove(HttpContext http, [Microsoft.AspNetCore.Mvc.FromBody] AccountCodeRequest? body, IOrganizationContextAccessor organization)
    {
        var (who, failure) = await RequireAsync(http, organization);
        if (who is null)
        {
            return failure!;
        }

        if (!who.Caller.Amr.Contains("mfa"))
        {
            return SecondStepRequired();
        }

        var code = body?.Code?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > 32)
        {
            return CodeInvalid();
        }

        return await who.Mfa.RemoveTotpAsync(who.Organization, who.Caller.UserId, code, http.RequestAborted) switch
        {
            MfaOutcome.Success => Results.NoContent(),
            MfaOutcome.NotEnrolled => ProblemResults.From(Error.Conflict("mfa.not_enrolled", "No authenticator is set up.")),
            _ => CodeInvalid(),
        };
    }
}
