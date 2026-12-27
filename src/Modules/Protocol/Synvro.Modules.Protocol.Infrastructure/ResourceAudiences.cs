using System.Security.Claims;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Resources (audiences), owner decision 2026-12-08 (<c>docs/requirements/proposal-resource-audiences.md</c>; FR-OID-004, FR-OID-003, FR-OID-010). AS-OID-23: at every issue at the
/// token endpoint (code, refresh, client credentials) the access token's audience is the identifiers of the resources owning its scopes, read now. It runs after OpenIddict's
/// <c>RestoreInternalClaims</c>, which would otherwise carry the resources (so the audience) of the refresh token over, so a deleted resource leaves the next token. Admin tokens keep their own audience.
/// </summary>
public sealed class ResourceAudiences(IOrganizationContextAccessor context, IResourceDirectory resources) : IOpenIddictServerHandler<ProcessSignInContext>
{
    public static readonly int Order = OpenIddictServerHandlers.RestoreInternalClaims.Descriptor.Order + 500;

    public async ValueTask HandleAsync(ProcessSignInContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        if (handlerContext.EndpointType != OpenIddictServerEndpointType.Token || handlerContext.Principal is not { } principal || principal.HasScope(AdminBearer.Scope) || principal.HasScope(EvaluateBearer.Scope))
        {
            return;
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var audiences = await resources.AudiencesForScopesAsync(organization, [.. principal.GetScopes()], handlerContext.CancellationToken);
        // OpenIddict makes the access token's aud from the principal's resources (PrepareAccessTokenPrincipal) and restores the refresh token's resources first; an empty list removes them.
        principal.SetResources([.. audiences]);
    }
}

/// <summary>AS-OID-23: a request naming a <c>resource</c> is <c>invalid_target</c> in R1, whatever OpenIddict would decide; the audience comes from the scopes.</summary>
public sealed class RefuseResourceParameter :
    IOpenIddictServerHandler<ValidateAuthorizationRequestContext>,
    IOpenIddictServerHandler<ValidateTokenRequestContext>
{
    public static readonly int AuthorizationOrder = OpenIddictServerHandlers.Authentication.ValidateResourceParameter.Descriptor.Order - 1;

    public static readonly int TokenOrder = OpenIddictServerHandlers.Exchange.ValidateResourceParameter.Descriptor.Order - 1;

    private const string Description = "The resource parameter is not supported; the audience follows from the requested scopes.";

    public ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.GetResources().Length > 0)
        {
            context.Reject(Errors.InvalidTarget, Description);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(ValidateTokenRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.GetResources().Length > 0)
        {
            context.Reject(Errors.InvalidTarget, Description);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// AS-OID-24, AS-OID-25. Replaces OpenIddict's <c>Introspection.ValidateAuthorizedParty</c> (7.9.0) at its order and keeps its rules: an access token with an audience and a presenter is
/// answered only to one of them, a refresh token with a presenter only to it. Added: the introspection client of a resource named in the token's audience is answered too. Stricter than
/// the built-in step (owner, 2026-12-20): an access token with a presenter and **no** audience is answered only to its presenter, not to any confidential client. **On every OpenIddict
/// upgrade, compare it with the built-in step.**
/// </summary>
public sealed class AuthorizeIntrospectingParty(IOrganizationContextAccessor context, IResourceDirectory resources) : IOpenIddictServerHandler<ValidateIntrospectionRequestContext>
{
    public static readonly int Order = OpenIddictServerHandlers.Introspection.ValidateAuthorizedParty.Descriptor.Order;

    /// <summary>Set when the caller is answered as a resource's introspection client, so that <see cref="AttachResourceScopes"/> gives it the scopes an audience caller gets.</summary>
    internal const string LinkedProperty = "synvro.introspection.resource_client";

    public async ValueTask HandleAsync(ValidateIntrospectionRequestContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        if (string.IsNullOrEmpty(handlerContext.ClientId) || handlerContext.GenericTokenPrincipal is not { } principal)
        {
            return; // OpenIddict's step needed a client id too (RequireClientIdParameter); introspection here always has one (AuthenticateIntrospectionClient).
        }

        var clientId = handlerContext.ClientId;
        if (principal.HasTokenType(TokenTypeIdentifiers.AccessToken)
            && !principal.HasAudience(clientId)
            && principal.HasClaim(Claims.Private.Presenter) && !principal.HasPresenter(clientId))
        {
            var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
            if (await resources.MayIntrospectAsync(organization, clientId, [.. principal.GetAudiences()], handlerContext.CancellationToken))
            {
                handlerContext.Transaction.Properties[LinkedProperty] = true;
                return;
            }

            handlerContext.Reject(Errors.InvalidToken, "The client application is not allowed to introspect the specified token.");
            return;
        }

        if (principal.HasTokenType(TokenTypeIdentifiers.RefreshToken)
            && principal.HasClaim(Claims.Private.Presenter) && !principal.HasPresenter(clientId))
        {
            handlerContext.Reject(Errors.InvalidToken, "The client application is not allowed to introspect the specified token.");
        }
    }
}

/// <summary>
/// AS-OID-24: OpenIddict gives the token's scopes only to a caller whose <c>client_id</c> is itself in the audience (<c>AttachApplicationClaims</c>). A resource's introspection client is
/// answered with them too. Nothing else is added.
/// </summary>
public sealed class AttachResourceScopes : IOpenIddictServerHandler<HandleIntrospectionRequestContext>
{
    public static readonly int Order = OpenIddictServerHandlers.Introspection.AttachApplicationClaims.Descriptor.Order + 1_000;

    public ValueTask HandleAsync(HandleIntrospectionRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Transaction.Properties.TryGetValue(AuthorizeIntrospectingParty.LinkedProperty, out var linked) && linked is true
            && context.GenericTokenPrincipal is { } principal && principal.HasTokenType(TokenTypeIdentifiers.AccessToken))
        {
            context.Scopes.UnionWith(principal.GetScopes());
        }

        return ValueTask.CompletedTask;
    }
}
