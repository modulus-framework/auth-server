using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.OidcFederation.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary><c>/account/v1/linked-accounts</c> (FR-FED-004), for the Account Portal's backend: the caller sees and removes their own links, never anyone's else.</summary>
internal static class AccountLinkedAccountsApi
{
    public static void MapAccountLinkedAccountsApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/account/v1/linked-accounts", (Delegate)List).Produces<ListPage<LinkedAccount>>().ExcludeFromDescription();
        endpoints.MapDelete("/account/v1/linked-accounts/{linkId}", (Delegate)Unlink).Produces(StatusCodes.Status204NoContent).ExcludeFromDescription();
    }

    private static (AccountCaller Caller, Guid Organization)? Caller(HttpContext http, IOrganizationContextAccessor organization) =>
        http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is { } caller && organization.Current is { } current ? (caller, current.OrganizationId.Value) : null;

    private static IResult NoCaller() => ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required."));

    private static async Task<IResult> List(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (Caller(http, organization) is not var (caller, org))
        {
            return NoCaller();
        }

        var links = await http.RequestServices.GetRequiredService<IAccountLinks>().ListAsync(org, caller.UserId, http.RequestAborted);
        return Results.Ok(new ListPage<LinkedAccount>(links, null));
    }

    private static async Task<IResult> Unlink(HttpContext http, IOrganizationContextAccessor organization, string linkId)
    {
        if (Caller(http, organization) is not var (caller, org))
        {
            return NoCaller();
        }

        var outcome = Guid.TryParse(linkId, out var id)
            ? await http.RequestServices.GetRequiredService<IAccountLinks>().UnlinkAsync(org, caller.UserId, id, http.RequestAborted)
            : UnlinkOutcome.NotFound;
        return outcome switch
        {
            UnlinkOutcome.Unlinked => Results.NoContent(),
            UnlinkOutcome.LastCredential => ProblemResults.From(Error.Conflict("federation.last_credential", "This is the only way to sign in to your account. Set a password first.")),
            _ => ProblemResults.From(Error.NotFound("federation.link_not_found", "No such linked account.")),
        };
    }
}
