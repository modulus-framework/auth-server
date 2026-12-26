using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary><c>/account/v1/devices</c> (FR-SES-010), for the Account Portal's backend: the caller lists and removes their own devices, never anyone else's.</summary>
internal static class AccountDevicesApi
{
    public static void MapAccountDevicesApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/account/v1/devices", (Delegate)List).ExcludeFromDescription();
        endpoints.MapDelete("/account/v1/devices/{deviceId}", (Delegate)Remove).ExcludeFromDescription();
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

        var devices = await http.RequestServices.GetRequiredService<IAccountDevices>().ListOwnAsync(org, caller.UserId, http.RequestAborted);
        return Results.Ok(new { items = devices, nextCursor = (string?)null });
    }

    private static async Task<IResult> Remove(HttpContext http, IOrganizationContextAccessor organization, string deviceId)
    {
        if (Caller(http, organization) is not var (caller, org))
        {
            return NoCaller();
        }

        if (!Guid.TryParse(deviceId, out var id) || await http.RequestServices.GetRequiredService<IAccountDevices>().RevokeOwnAsync(org, caller.UserId, id, http.RequestAborted) is not { } ended)
        {
            return ProblemResults.From(Error.NotFound("device.not_found", "No such device."));
        }

        var tokens = http.RequestServices.GetRequiredService<ISessionTokenRevoker>();
        foreach (var session in ended)
        {
            await tokens.RevokeForSessionAsync(org, session, http.RequestAborted);
        }

        return Results.NoContent();
    }
}
