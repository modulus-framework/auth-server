using OpenIddict.Abstractions;
using OpenIddict.Server;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// FR-OID-005, AS-OID-07: at every issue at the token endpoint the tokens live the shorter of the application's and the organization's chosen lifetime, and the platform's where neither chose.
/// It runs after OpenIddict's <c>RestoreInternalClaims</c>, which would otherwise carry the lifetimes of the refresh token over, so a changed choice applies at the next issue.
/// </summary>
public sealed class ChosenTokenLifetimes(IOrganizationContextAccessor context, IProtocolClientDirectory clients, IServiceProvider services) : IOpenIddictServerHandler<ProcessSignInContext>
{
    public static readonly int Order = OpenIddictServerHandlers.RestoreInternalClaims.Descriptor.Order + 600;

    public async ValueTask HandleAsync(ProcessSignInContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        if (handlerContext.EndpointType != OpenIddictServerEndpointType.Token || handlerContext.Principal is not { } principal)
        {
            return;
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var chosen = services.GetService(typeof(IOrganizationTokenPolicy)) is IOrganizationTokenPolicy policy
            ? await policy.ReadAsync(organization, handlerContext.CancellationToken)
            : TokenLifetimes.None;
        if ((handlerContext.ClientId ?? handlerContext.Request?.ClientId) is { } clientId
            && (await clients.FindAsync(organization, clientId, handlerContext.CancellationToken))?.Lifetimes is { } own)
        {
            chosen = chosen.Shortest(own);
        }

        var access = Span(chosen.AccessTokenMinutes);
        // An admin token is already cut to what is left of the administrators' limit (AS-SES-20); never lengthen that.
        if (principal.HasScope(AdminBearer.Scope) && principal.GetAccessTokenLifetime() is { } left && (access is null || left < access))
        {
            access = left;
        }

        principal.SetAccessTokenLifetime(access);
        principal.SetIdentityTokenLifetime(Span(chosen.IdTokenMinutes));
        principal.SetRefreshTokenLifetime(Span(chosen.RefreshTokenMinutes));

        static TimeSpan? Span(int? minutes) => minutes is { } m ? TimeSpan.FromMinutes(m) : null;
    }
}
