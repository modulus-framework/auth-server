using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Bearer authentication of the account API (FR-USR-003, AS-USR-46; owner decisions 2026-12-01). Accepted is only a person's access token of this organization with the <c>account</c>
/// scope, issued to its Account Portal client, while the session it was issued under is live. A token that cannot be used, or whose session has ended, is 401; any other valid token is
/// 403. A cookie never authenticates here, so no other site can make a browser call it.
/// </summary>
public static class AccountBearer
{
    /// <summary>When a person signs in, only the Account Portal client may receive it; no client receives it for itself (FR-APP-008, AS-APP-17).</summary>
    public const string Scope = "account";

    internal const string Prefix = "/account/v1";

    private static IResult Forbidden() => ProblemResults.From(Error.Forbidden("account.forbidden", "This token may not use the account API."));

    private static IResult Invalid() => ProblemResults.From(Error.Unauthorized("auth.invalid_token", "The bearer token is not valid."));

    /// <summary>After <see cref="AdminBearer.UseAdminBearer"/>, which gives the request back its path.</summary>
    internal static IApplicationBuilder UseAccountBearer(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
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
                await Invalid().ExecuteAsync(http);
                return;
            }

            var organization = (http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
            var clientId = principal.GetClaim(Claims.ClientId) ?? principal.GetPresenters().FirstOrDefault();
            if (!principal.HasScope(Scope)
                || principal.GetClaim(AdminBearer.ApplicationClaim) is not null
                || !Guid.TryParse(principal.GetClaim(Claims.Subject), out var user)
                || clientId is null
                || (await http.RequestServices.GetRequiredService<IProtocolClientDirectory>().FindAsync(organization, clientId, http.RequestAborted))?.IsAccountPortal != true)
            {
                await Forbidden().ExecuteAsync(http);
                return;
            }

            // The access token does not name its session: the authorization it belongs to does. Paths that end a session do not all revoke its tokens, so the session is asked for itself.
            if (!Guid.TryParse(principal.GetAuthorizationId(), out var authorization)
                || await http.RequestServices.GetRequiredService<Stores.ProtocolDbContext>().Set<Stores.OidcAuthorization>()
                    .Where(a => a.Id == authorization).Select(a => a.SessionId).SingleOrDefaultAsync(http.RequestAborted) is not { } sessionId
                || await http.RequestServices.GetRequiredService<ISessionRotation>().FindLiveAsync(organization, sessionId, http.RequestAborted) is not { } session
                || session.UserId != user)
            {
                await Invalid().ExecuteAsync(http);
                return;
            }

            http.RequestServices.GetRequiredService<AccountCallerHolder>().Current = new AccountCaller(user, sessionId, principal.GetClaims(Claims.AuthenticationMethodReference).ToArray());
            await next(http);
        });
}

internal sealed class AccountCallerHolder : IAccountCallerAccessor
{
    public AccountCaller? Current { get; set; }
}
