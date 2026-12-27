using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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

/// <summary>Body of a deletion request. Anything else in it is ignored: who is deleted is the caller.</summary>
internal sealed record AccountDeletionRequest(bool? Confirm, string? CurrentPassword, string? Code);

/// <summary><c>/account/v1/deletion-request</c> and <c>/account/v1/data-export</c> (FR-USR-009, FR-ACC-001): a person deletes their own account and takes their own data.</summary>
internal static class AccountDataApi
{
    private static readonly RateRule[] Limit = [new(5, TimeSpan.FromMinutes(1))];

    public static void MapAccountDataApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/account/v1/deletion-request", (Delegate)Request).Produces<PendingDeletion>(StatusCodes.Status202Accepted).ExcludeFromDescription();
        endpoints.MapGet("/account/v1/deletion-request", (Delegate)Read).Produces<PendingDeletion>().ExcludeFromDescription();
        endpoints.MapDelete("/account/v1/deletion-request", (Delegate)Cancel).Produces(StatusCodes.Status204NoContent).ExcludeFromDescription();
        endpoints.MapGet("/account/v1/data-export", (Delegate)Export).Produces<DataExportResponse>(StatusCodes.Status202Accepted).ExcludeFromDescription();
        endpoints.MapGet("/account/v1/data-export/{jobId:guid}", (Delegate)Download).Produces<JsonElement>().ExcludeFromDescription();
    }

    private static IResult Unauthenticated() => ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required."));

    private static (AccountCaller? Caller, Guid OrganizationId) Who(HttpContext http, IOrganizationContextAccessor organization) =>
        organization.Current is { } current && http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is { } caller ? (caller, current.OrganizationId.Value) : (null, Guid.Empty);

    private static async Task<IResult> Request(HttpContext http, [FromBody] AccountDeletionRequest? body, IOrganizationContextAccessor organization)
    {
        if (Who(http, organization) is not { Caller: { } caller, OrganizationId: var organizationId })
        {
            return Unauthenticated();
        }

        // The password is asked for again: as for a change of it, not faster than this.
        var decision = await http.RequestServices.GetRequiredService<SharedRateLimiter>()
            .AcquireAsync($"r:{organizationId}:rl:account-deletion:{caller.UserId:N}", Limit, http.RequestAborted);
        if (!decision.Allowed)
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(decision.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return ProblemResults.From(Error.RateLimited("rate_limit.exceeded", "Too many requests. Try again later."));
        }

        async Task<Result> SecondStep(CancellationToken cancellationToken)
        {
            var methods = await SecondStepMethods.EnrolledAsync(http.RequestServices, organizationId, caller.UserId, cancellationToken);
            if (methods.Count == 0)
            {
                return Result.Success();
            }

            var (outcome, _) = await SecondStepMethods.VerifyAsync(methods, organizationId, caller.UserId, body?.Code?.Trim(), cancellationToken);
            return outcome == MfaOutcome.Success ? Result.Success() : Result.Failure(Error.Validation("mfa.code_invalid", "The code is not correct, was used before, or codes are temporarily locked."));
        }

        var result = await http.RequestServices.GetRequiredService<IAccountDeletionPort>()
            .RequestAsync(organizationId, caller.UserId, caller.SessionId, body?.Confirm == true, body?.CurrentPassword, SecondStep, http.RequestAborted);
        return result.IsFailure ? ProblemResults.From(result.Error) : Results.Json(result.Value, statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> Read(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (Who(http, organization) is not { Caller: { } caller, OrganizationId: var organizationId })
        {
            return Unauthenticated();
        }

        return await http.RequestServices.GetRequiredService<IAccountDeletionPort>().FindAsync(organizationId, caller.UserId, http.RequestAborted) is { } pending
            ? Results.Ok(pending)
            : ProblemResults.From(Error.NotFound("user.deletion_not_requested", "No deletion of this account is pending."));
    }

    private static async Task<IResult> Cancel(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (Who(http, organization) is not { Caller: { } caller, OrganizationId: var organizationId })
        {
            return Unauthenticated();
        }

        await http.RequestServices.GetRequiredService<IAccountDeletionPort>().CancelAsync(organizationId, caller.UserId, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> Export(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (Who(http, organization) is not { Caller: { } caller, OrganizationId: var organizationId })
        {
            return Unauthenticated();
        }

        var result = await http.RequestServices.GetRequiredService<IDataExportPort>().RequestAsync(organizationId, caller.UserId, http.RequestAborted);
        return result.IsFailure ? ProblemResults.From(result.Error) : Results.Json(new DataExportResponse(result.Value, "ready"), statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> Download(HttpContext http, Guid jobId, IOrganizationContextAccessor organization)
    {
        if (Who(http, organization) is not { Caller: { } caller, OrganizationId: var organizationId })
        {
            return Unauthenticated();
        }

        var result = await http.RequestServices.GetRequiredService<IDataExportPort>().BuildAsync(organizationId, caller.UserId, jobId, http.RequestAborted);
        if (result.IsFailure)
        {
            return ProblemResults.From(result.Error);
        }

        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentDisposition = "attachment; filename=\"my-data.json\"";
        return Results.Content(result.Value, "application/json");
    }
}
