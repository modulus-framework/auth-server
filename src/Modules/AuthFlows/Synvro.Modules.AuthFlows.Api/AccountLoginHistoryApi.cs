using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Audit.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary><c>GET /account/v1/login-history</c> (FR-ACC-001): the caller's own recent sign-ins and refused attempts, newest first (at most 50). No address, no device: none is shown until the owner decides on it.</summary>
internal static class AccountLoginHistoryApi
{
    private const int Shown = 50;

    public static void MapAccountLoginHistoryApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/account/v1/login-history", (Delegate)List).Produces<ListPage<LoginHistoryItem>>().ExcludeFromDescription();

    private static async Task<IResult> List(HttpContext http, IOrganizationContextAccessor organization)
    {
        if (http.RequestServices.GetService<IAccountCallerAccessor>()?.Current is not { } caller || organization.Current is null)
        {
            return ProblemResults.From(Error.Unauthorized("auth.unauthenticated", "A bearer token is required."));
        }

        var items = await http.RequestServices.GetRequiredService<IOwnSignInHistory>().ListAsync(caller.UserId, Shown, http.RequestAborted);
        return Results.Ok(new ListPage<LoginHistoryItem>([.. items.Select(i => new LoginHistoryItem(i.At, i.Outcome, i.Methods, i.Failure))], null));
    }
}
