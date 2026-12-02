using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Consent.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// <c>/account/v1/consents</c> (FR-CNS-003, AS-CNS-04), for the Account Portal's backend: the caller lists what they granted and revokes it, never anyone's else. Revoking ends the consent and the
/// application's token families for that person in the same request; the consent is ended first, so a failure while revoking tokens leaves the person with no consent rather than a live one.
/// </summary>
internal static class AccountConsentsApi
{
    public static void MapAccountConsentsApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/account/v1/consents", (Delegate)List).ExcludeFromDescription();
        endpoints.MapDelete("/account/v1/consents/{applicationId}", (Delegate)Revoke).ExcludeFromDescription();
    }

    private static IResult Unauthenticated() => ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required."));

    private static async Task<IResult> List(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is not { } caller || organization.Current is not { } current || http.RequestServices.GetService<IAccountConsents>() is not { } consents)
        {
            return Unauthenticated();
        }

        var items = await consents.ListAsync(current.OrganizationId.Value, caller.UserId, http.RequestAborted);
        var names = await http.RequestServices.GetRequiredService<IApplicationNames>().NamesAsync([.. items.Select(i => i.ApplicationId)], http.RequestAborted);
        return Results.Ok(new
        {
            items = items.Select(i => new { id = i.Id, applicationId = i.ApplicationId, applicationName = names.GetValueOrDefault(i.ApplicationId) ?? "Unknown application", grantedScopes = i.Scopes, grantedAt = i.GrantedAt, expiresAt = i.ExpiresAt }),
            nextCursor = (string?)null,
        });
    }

    private static async Task<IResult> Revoke(HttpContext http, IOrganizationContextAccessor organization, string applicationId)
    {
        if (http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is not { } caller || organization.Current is not { } current || http.RequestServices.GetService<IAccountConsents>() is not { } consents)
        {
            return Unauthenticated();
        }

        if (!Guid.TryParse(applicationId, out var application) || application == Guid.Empty || !await consents.RevokeAsync(current.OrganizationId.Value, caller.UserId, application, http.RequestAborted))
        {
            return ProblemResults.From(Error.NotFound("consent.not_found", "No such consent."));
        }

        await http.RequestServices.GetRequiredService<IUserApplicationTokenRevoker>().RevokeForUserAndApplicationAsync(current.OrganizationId.Value, caller.UserId, application, http.RequestAborted);
        return Results.NoContent();
    }
}
