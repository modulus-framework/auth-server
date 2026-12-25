using OpenIddict.Abstractions;
using OpenIddict.Server;
using Synvro.Modules.Consent.Contracts;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Authorization request, part 1 (FR-OID-006): the client must exist in <b>this organization</b>, be allowed the authorization code grant, and the <c>redirect_uri</c> must equal a registered one
/// exactly. Only then is the redirect URI accepted, so every later error (bad PKCE, response type, scope) is returned to the client, while an unknown client or an unregistered URI never
/// gets a redirect (open-redirect protection). Runs before OpenIddict's own parameter checks.
/// </summary>
public sealed class ValidateClientAndRedirectUri(IOrganizationContextAccessor context, IProtocolClientDirectory directory) : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    /// <summary>Right after OpenIddict's <c>ValidateRedirectUriParameter</c> and before its response type, scope and PKCE checks.</summary>
    public const int Order = -2_147_378_700;

    internal const string ApplicationProperty = "synvro.protocol_application";

    public async ValueTask HandleAsync(ValidateAuthorizationRequestContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        var current = context.Current ?? throw new OrganizationContextMissingException();
        var application = string.IsNullOrEmpty(handlerContext.ClientId) ? null : await directory.FindAsync(current.OrganizationId.Value, handlerContext.ClientId, handlerContext.CancellationToken);
        if (application is null)
        {
            handlerContext.Reject(Errors.InvalidClient, "The client is not registered.");
            return;
        }

        if (!application.GrantTypes.Contains(GrantTypes.AuthorizationCode))
        {
            handlerContext.Reject(Errors.UnauthorizedClient, "The client may not use the authorization code flow.");
            return;
        }

        var redirect = handlerContext.Request.RedirectUri;
        if (string.IsNullOrEmpty(redirect) || !application.RedirectUris.Contains(redirect, StringComparer.Ordinal))
        {
            handlerContext.Reject(Errors.InvalidRequest, "The redirect_uri does not match a registered URI.");
            return;
        }

        handlerContext.SetRedirectUri(redirect);
        handlerContext.Transaction.Properties[ApplicationProperty] = application;
    }
}

/// <summary>
/// Request objects (<c>request</c>, <c>request_uri</c>) are not supported and are never read. The answer goes to the client's redirect address (OIDC Core 3.1.2.6), so this runs only
/// after <see cref="ValidateClientAndRedirectUri"/> has accepted it: an unregistered address is never redirected to.
/// </summary>
public sealed class RefuseRequestObjects : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public const int Order = ValidateClientAndRedirectUri.Order + 1;

    public ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.IsNullOrEmpty(context.Request.Request))
        {
            context.Reject(Errors.RequestNotSupported, "The request parameter is not supported.");
        }
        else if (!string.IsNullOrEmpty(context.Request.RequestUri))
        {
            context.Reject(Errors.RequestUriNotSupported, "The request_uri parameter is not supported.");
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// RFC 6749 section 4.1.2.1 and OIDC Core 3.1.2.6: once the client and its redirect address are accepted, an error goes back to the client. OpenIddict shows every validation error on a
/// page of its own, so the address is put back here. Only an address <see cref="ValidateClientAndRedirectUri"/> accepted (an exact registered one) is ever used; errors raised before it
/// (request limits, unknown client, unregistered address) stay local.
/// </summary>
public sealed class ReturnErrorsToTheClient : IOpenIddictServerHandler<ApplyAuthorizationResponseContext>
{
    public static readonly int Order = OpenIddictServerHandlers.Authentication.AttachRedirectUri.Descriptor.Order + 1;

    public ValueTask HandleAsync(ApplyAuthorizationResponseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrEmpty(context.RedirectUri) && !string.IsNullOrEmpty(context.Error)
            && context.Transaction.Properties.ContainsKey(ValidateClientAndRedirectUri.ApplicationProperty))
        {
            context.RedirectUri = context.Request?.RedirectUri;
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Authorization request, part 2: the requested scopes must be allowed for the application. A third-party application needs the person's consent (module 012); without that module it fails closed
/// with <c>access_denied</c>.
/// </summary>
public sealed class ValidateClientPolicy(IEnumerable<IAuthorizationConsent> consent) : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Transaction.Properties.GetValueOrDefault(ValidateClientAndRedirectUri.ApplicationProperty) is not ProtocolApplication application)
        {
            context.Reject(Errors.ServerError, "The client was not validated.");
            return default;
        }

        // FR-APP-010, AB-05: PKCE is required unless this confidential application of the organization switched it off; a public or platform client needs it whatever is stored.
        // Only S256 exists (plain is removed), and a challenge that was sent is verified at the token endpoint either way.
        if (string.IsNullOrEmpty(context.Request.CodeChallenge)
            && (application.RequirePkce || !application.IsConfidential || application.MayActAsAdministrator || application.IsAccountPortal))
        {
            context.Reject(Errors.InvalidRequest, "The code_challenge parameter is required.");
            return default;
        }

        if (context.Request.GetScopes().Any(scope => !application.AllowedScopes.Contains(scope)))
        {
            context.Reject(Errors.InvalidScope, "A requested scope is not allowed for this client.");
            return default;
        }

        // FR-APP-008: checked here whatever is stored, because the code would go to the application's redirect URI and act as the signed-in person.
        if (context.Request.GetScopes().Contains(AdminBearer.Scope) && !application.MayActAsAdministrator)
        {
            context.Reject(Errors.InvalidScope, "A requested scope is not allowed for this client.");
            return default;
        }

        // AS-APP-17, in the same way: the account scope goes to the Account Portal client only, whatever is stored.
        if (context.Request.GetScopes().Contains(AccountBearer.Scope) && !application.IsAccountPortal)
        {
            context.Reject(Errors.InvalidScope, "A requested scope is not allowed for this client.");
            return default;
        }

        if (!application.FirstParty && !consent.Any())
        {
            context.Reject(Errors.AccessDenied, "User consent is required and is not available yet.");
        }

        return default;
    }
}

/// <summary>
/// FR-APP-007: OpenIddict authenticates the client from its own application row, so the application of module 008 is mirrored into the stores before OpenIddict's
/// <c>ValidateAuthentication</c> runs, on the authorization and the token endpoint. An unknown or disabled application is not mirrored and fails there as an unknown client.
/// </summary>
public sealed class MirrorApplication(IOrganizationContextAccessor context, IProtocolClientDirectory directory, Stores.ApplicationMirror mirror) :
    IOpenIddictServerHandler<ValidateAuthorizationRequestContext>,
    IOpenIddictServerHandler<ValidateTokenRequestContext>
{
    /// <summary>Just before OpenIddict's <c>ValidateAuthentication</c> on each endpoint.</summary>
    public const int AuthorizationOrder = -2_147_380_700;

    public const int TokenOrder = -2_147_369_700;

    public ValueTask HandleAsync(ValidateAuthorizationRequestContext handlerContext) => MirrorAsync(handlerContext?.ClientId, handlerContext!.CancellationToken);

    public ValueTask HandleAsync(ValidateTokenRequestContext handlerContext) => MirrorAsync(handlerContext?.ClientId, handlerContext!.CancellationToken);

    private async ValueTask MirrorAsync(string? clientId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return;
        }

        var current = context.Current ?? throw new OrganizationContextMissingException();
        if (await directory.FindAsync(current.OrganizationId.Value, clientId, cancellationToken) is { } application)
        {
            await mirror.EnsureAsync(current.OrganizationId.Value, application, cancellationToken);
        }
    }
}
