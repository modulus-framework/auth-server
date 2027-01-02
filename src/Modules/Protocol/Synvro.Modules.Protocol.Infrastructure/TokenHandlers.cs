using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Synvro.Modules.Sessions.Contracts;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Token endpoint validation (FR-OID-002, FR-OID-006). Client credentials: authenticate the client of this organization and allow only its scopes (AS-OID-14). Authorization code: the client must
/// exist and be allowed the grant; a confidential client must authenticate, a public one must not send a secret (PKCE protects it, validated by OpenIddict before this runs).
/// Unknown client and wrong secret give the same error.
/// </summary>
public sealed class ValidateTokenRequest(IOrganizationContextAccessor context, IProtocolClientDirectory clients, RequestLimits limits, ClientProof proof) : IOpenIddictServerHandler<ValidateTokenRequestContext>
{
    internal const string ClientProperty = "synvro.protocol_client";

    /// <summary>The authenticated application of a code or refresh token exchange.</summary>
    internal const string UserClientProperty = "synvro.protocol_user_client";

    public async ValueTask HandleAsync(ValidateTokenRequestContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        var current = context.Current ?? throw new OrganizationContextMissingException();
        var organization = current.OrganizationId.Value;
        var request = handlerContext.Request;

        if (request.IsClientCredentialsGrantType())
        {
            var client = string.IsNullOrEmpty(handlerContext.ClientId)
                ? null
                : await proof.AuthenticateAsync(handlerContext.Transaction, organization, handlerContext.ClientId, handlerContext.ClientSecret, handlerContext.CancellationToken);
            if (client is null)
            {
                handlerContext.Reject(Errors.InvalidClient, "The client authentication failed.");
                return;
            }

            if (!await WithinLimitAsync(handlerContext, organization, client.ClientId, confidential: true))
            {
                return;
            }

            if (request.GetScopes().Any(scope => !client.AllowedScopes.Contains(scope)))
            {
                handlerContext.Reject(Errors.InvalidScope, "A requested scope is not allowed for this client.");
                return;
            }

            handlerContext.Transaction.Properties[ClientProperty] = client;
            return;
        }

        if (request.IsAuthorizationCodeGrantType() || request.IsRefreshTokenGrantType())
        {
            var grant = request.IsRefreshTokenGrantType() ? GrantTypes.RefreshToken : GrantTypes.AuthorizationCode;
            var application = string.IsNullOrEmpty(handlerContext.ClientId) ? null : await clients.FindAsync(organization, handlerContext.ClientId, handlerContext.CancellationToken);
            if (application is null || !application.GrantTypes.Contains(grant))
            {
                handlerContext.Reject(Errors.InvalidClient, "The client authentication failed.");
                return;
            }

            var authenticated = application.IsConfidential
                ? await proof.AuthenticateAsync(handlerContext.Transaction, organization, application.ClientId, handlerContext.ClientSecret, handlerContext.CancellationToken) is not null
                : string.IsNullOrEmpty(handlerContext.ClientSecret) && !ClientProof.IsAssertion(request);
            if (!authenticated)
            {
                handlerContext.Reject(Errors.InvalidClient, "The client authentication failed.");
                return;
            }

            if (!await WithinLimitAsync(handlerContext, organization, application.ClientId, application.IsConfidential))
            {
                return;
            }

            handlerContext.Transaction.Properties[UserClientProperty] = application;
        }
    }

    /// <summary>
    /// 60 token requests a minute (AS-OID-16), asked once the client is authenticated. A code or refresh token is redeemed only after validation, so a refused request does not use it up.
    /// </summary>
    private async ValueTask<bool> WithinLimitAsync(ValidateTokenRequestContext handlerContext, Guid organization, string clientId, bool confidential)
    {
        var http = handlerContext.Transaction.GetHttpRequest()?.HttpContext ?? throw new InvalidOperationException("No HTTP request to limit.");
        var decision = await limits.TokenAsync(organization, clientId, confidential ? null : RequestLimits.AddressOf(http), handlerContext.CancellationToken);
        if (!decision.Allowed)
        {
            RequestLimits.Refuse(handlerContext, http, decision.RetryAfter, "Too many token requests. Try again later.");
        }

        return decision.Allowed;
    }
}

public sealed class HandleTokenRequest(
    IOrganizationContextAccessor context,
    Synvro.Modules.UsersCredentials.Contracts.IUserProfileReader profiles,
    IServiceProvider services,
    Stores.ProtocolDbContext db,
    TimeProvider time) : IOpenIddictServerHandler<HandleTokenRequestContext>
{
    public async ValueTask HandleAsync(HandleTokenRequestContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        var request = handlerContext.Request!;
        if (request.IsClientCredentialsGrantType() && handlerContext.Transaction.Properties.GetValueOrDefault(ValidateTokenRequest.ClientProperty) is ProtocolClient client)
        {
            // AS-APP-17: no client acts for itself with the account scope, the Account Portal's included. The account API is for a signed-in person.
            if (request.GetScopes().Contains(AccountBearer.Scope))
            {
                handlerContext.Reject(Errors.InvalidScope, "A requested scope is not allowed for this client.");
                return;
            }

            var identity = new ClaimsIdentity("Synvro.Protocol", Claims.Name, Claims.Role);
            identity.SetClaim(Claims.Subject, client.ClientId);
            identity.SetScopes(request.GetScopes());
            if (client.ApplicationId is { } applicationId && (request.GetScopes().Contains(AdminBearer.Scope) || request.GetScopes().Contains(EvaluateBearer.Scope)))
            {
                identity.SetClaim(AdminBearer.ApplicationClaim, applicationId.ToString());
            }

            // AS-APP-35: a machine client has no attributes, so the constant claims of its scopes only.
            if (context.Current is { } machine)
            {
                ScopeMappedClaims.AddTo(identity, await ScopeMappedClaims.ForAsync(services, machine.OrganizationId.Value, null, request.GetScopes(), handlerContext.CancellationToken));
            }

            foreach (var claim in identity.Claims)
            {
                claim.SetDestinations(Destinations.AccessToken);
            }

            var clientPrincipal = new ClaimsPrincipal(identity);
            if (identity.HasClaim(c => c.Type == AdminBearer.ApplicationClaim))
            {
                // The admin API and the evaluate API are different audiences; a token asking for both is an administrator's.
                clientPrincipal.SetAudiences(request.GetScopes().Contains(AdminBearer.Scope) ? AdminBearer.Audience : EvaluateBearer.Audience);
            }

            handlerContext.SignIn(clientPrincipal);
            return;
        }

        // The code or refresh token was validated, and redeemed or revoked on reuse, by OpenIddict's stores (single use, AS-OID-02; rotation and family revocation, AS-OID-04).
        // Everything that can fail validation (verifier, redirect URI, client) ran before this point, so a failed attempt does not burn the code.
        if (request.IsAuthorizationCodeGrantType() || request.IsRefreshTokenGrantType())
        {
            var source = request.IsAuthorizationCodeGrantType() ? handlerContext.AuthorizationCodePrincipal : handlerContext.RefreshTokenPrincipal;
            if (source is null)
            {
                handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                return;
            }

            // FR-APP-008 again at the exchange: a grant issued before this rule, or to a client that is no longer the admin sign-in client, gets no admin token.
            if (source.HasScope(AdminBearer.Scope)
                && handlerContext.Transaction.Properties.GetValueOrDefault(ValidateTokenRequest.UserClientProperty) is not ProtocolApplication { MayActAsAdministrator: true })
            {
                handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                return;
            }

            if (source.HasScope(AccountBearer.Scope)
                && handlerContext.Transaction.Properties.GetValueOrDefault(ValidateTokenRequest.UserClientProperty) is not ProtocolApplication { IsAccountPortal: true })
            {
                handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                return;
            }

            // AS-APP-08 again at every exchange: someone taken out of the group gets no further tokens.
            if (context.Current is { } organization && Guid.TryParse(source.GetClaim(Claims.Subject), out var subject)
                && !await AssignmentGate.AllowsAsync(services, handlerContext.Transaction.Properties.GetValueOrDefault(ValidateTokenRequest.UserClientProperty) as ProtocolApplication, organization.OrganizationId.Value, subject, handlerContext.CancellationToken))
            {
                handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                return;
            }

            // FR-CNS-002, FR-CNS-003 again at every exchange: a consent that expired or was revoked ends the grant, whether or not its tokens were revoked. The platform's own sign-in clients
            // are never asked about.
            if (context.Current is { } consenting && Guid.TryParse(source.GetClaim(Claims.Subject), out var consenter)
                && handlerContext.Transaction.Properties.GetValueOrDefault(ValidateTokenRequest.UserClientProperty) is ProtocolApplication { MayActAsAdministrator: false, IsAccountPortal: false, ApplicationId: { } consented }
                && services.GetService(typeof(Synvro.Modules.Consent.Contracts.IAuthorizationConsent)) is Synvro.Modules.Consent.Contracts.IAuthorizationConsent consent
                && !await consent.StillGrantedAsync(consenting.OrganizationId.Value, consenter, consented, [.. source.GetScopes()], handlerContext.CancellationToken))
            {
                handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                return;
            }

            // FR-ORG-005 again at every exchange: a rule or a membership that came after the sign-in ends the grant, and the next sign-in asks for the second factor.
            if (context.Current is { } signedIn && Guid.TryParse(source.GetClaim(Claims.Subject), out var person)
                && !await UnitMfaGate.AllowsAsync(services, source.GetClaims(Claims.AuthenticationMethodReference), signedIn.OrganizationId.Value, person, handlerContext.CancellationToken))
            {
                handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                return;
            }

            // AS-SES-19: nothing issued under a sign-in outlives the organization's session lifetime, offline_access included. A grant whose session cannot be found is refused.
            if (!await SignInStillWithinLifetimeAsync(source, handlerContext.CancellationToken))
            {
                handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                return;
            }

            // AS-SES-20: nor does an admin grant, past the administrators' limit. Without a readable auth_time there is no admin access.
            TimeSpan? adminTimeLeft = null;
            if (source.HasScope(AdminBearer.Scope))
            {
                adminTimeLeft = AdminBearer.AuthTimeOf(source) is { } authTime ? AdminBearer.TimeLeft(authTime, time.GetUtcNow()) : TimeSpan.Zero;
                if (adminTimeLeft < TimeSpan.FromSeconds(1))
                {
                    handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                    return;
                }
            }

            // AS-APP-38: what the person may still be granted; a scope whose permissions are gone leaves the grant here.
            IReadOnlyList<string> scopes = [.. source.GetScopes()];
            if (context.Current is { } permitting && Guid.TryParse(source.GetClaim(Claims.Subject), out var permitted))
            {
                scopes = await ScopePermissionGate.AllowedAsync(services, permitting.OrganizationId.Value, permitted, scopes, handlerContext.CancellationToken);
            }

            var identity = new ClaimsIdentity("Synvro.Protocol", Claims.Name, Claims.Role);
            foreach (var claim in source.Claims.Where(c => c.Type is Claims.Subject or Claims.AuthenticationTime or Claims.AuthenticationMethodReference or "sid"))
            {
                var copy = new Claim(claim.Type, claim.Value, claim.ValueType);
                // auth_time and amr also reach the access token: the admin API judges step-up from them (FR-API-002). sid is for the ID token only (Back-Channel Logout).
                copy.SetDestinations(claim.Type == "sid" ? [Destinations.IdentityToken] : [Destinations.AccessToken, Destinations.IdentityToken]);
                identity.AddClaim(copy);
            }

            // How strong the sign-in was (FR-AUT-002), from the methods the session recorded.
            identity.AddClaim(new Claim(Claims.AuthenticationContextReference, Synvro.Modules.Protocol.Contracts.AcrValues.Of(source.GetClaims(Claims.AuthenticationMethodReference)))
                .SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));

            var principal = new ClaimsPrincipal(identity);
            // Claims by scope go to the ID token only (FR-OID-004); the access token stays small and userinfo reads them fresh. A user who is no longer Active gets no tokens.
            if (context.Current is { } current && Guid.TryParse(source.GetClaim(Claims.Subject), out var userId) && source.HasScope(Scopes.OpenId))
            {
                if (await profiles.FindAsync(current.OrganizationId.Value, userId, handlerContext.CancellationToken) is not { } profile)
                {
                    handlerContext.Reject(Errors.InvalidGrant, "The grant is invalid.");
                    return;
                }

                foreach (var (type, value) in ScopeClaims.For(profile, scopes))
                {
                    identity.AddClaim(new Claim(type, value, type == Claims.EmailVerified ? ClaimValueTypes.Boolean : ClaimValueTypes.String).SetDestinations(Destinations.IdentityToken));
                }
            }

            // FR-AZ-001: read at every issue, so a role taken away or a group left is seen at the next refresh.
            if (context.Current is { } claiming && Guid.TryParse(source.GetClaim(Claims.Subject), out var claimed))
            {
                AuthorizationClaims.AddTo(identity, await AuthorizationClaims.ForAsync(services, claiming.OrganizationId.Value, claimed, scopes, handlerContext.CancellationToken));
                // AS-APP-34: what the granted scopes map, read at every issue as well.
                ScopeMappedClaims.AddTo(identity, await ScopeMappedClaims.ForAsync(services, claiming.OrganizationId.Value, claimed, scopes, handlerContext.CancellationToken), Destinations.AccessToken, Destinations.IdentityToken);
            }

            // The scopes are those of the original grant, less any the person may no longer have; a refresh request may only narrow them (OpenIddict checks that), never widen.
            principal.SetScopes(scopes);
            if (adminTimeLeft is { } left)
            {
                principal.SetAudiences(AdminBearer.Audience);
                // No admin access token is valid past the limit.
                if (left < (handlerContext.Options.AccessTokenLifetime ?? left))
                {
                    principal.SetAccessTokenLifetime(left);
                }
            }

            // The authorization is the token family: reuse of any member revokes all of it.
            if (source.GetAuthorizationId() is { } authorizationId)
            {
                principal.SetAuthorizationId(authorizationId);
            }

            handlerContext.SignIn(principal);
        }
    }

    /// <summary>The session is recorded on the token family (the authorization) when the code is issued.</summary>
    private async Task<bool> SignInStillWithinLifetimeAsync(ClaimsPrincipal source, CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || !Guid.TryParse(source.GetAuthorizationId(), out var authorizationId)
            || services.GetService(typeof(ISessionService)) is not ISessionService sessions)
        {
            return false;
        }

        var sessionId = await db.Set<Stores.OidcAuthorization>().Where(a => a.Id == authorizationId).Select(a => a.SessionId).SingleOrDefaultAsync(cancellationToken);
        return sessionId is { } session && await sessions.IsWithinLifetimeAsync(current.OrganizationId.Value, session, cancellationToken);
    }
}

/// <summary>
/// Introspection and revocation (FR-OID-003): OpenIddict's own secret check is removed (module 008 owns client authentication), so these endpoints authenticate the caller here.
/// Introspection needs a confidential client; revocation also accepts a public client (it can only revoke its own tokens, which OpenIddict checks). Unknown client and wrong
/// secret look the same.
/// </summary>
public sealed class AuthenticateIntrospectionClient(IOrganizationContextAccessor context, IProtocolClientDirectory clients, Stores.ApplicationMirror mirror, RequestLimits limits, ClientProof proof) :
    IOpenIddictServerHandler<ValidateIntrospectionRequestContext>,
    IOpenIddictServerHandler<ValidateRevocationRequestContext>
{
    public const int Order = -2_147_400_000;

    /// <summary>A signed assertion can only be judged after OpenIddict has verified it, so such a request is looked at twice: here first only to mirror the client and its keys, then at this order.</summary>
    public static readonly int AssertionOrder = OpenIddictServerHandlers.Introspection.ValidateAuthentication.Descriptor.Order + 500;

    public ValueTask HandleAsync(ValidateIntrospectionRequestContext handlerContext) =>
        AuthenticateAsync(handlerContext, handlerContext!.ClientId, handlerContext.ClientSecret, requireSecret: true);

    public ValueTask HandleAsync(ValidateRevocationRequestContext handlerContext) =>
        AuthenticateAsync(handlerContext, handlerContext!.ClientId, handlerContext.ClientSecret, requireSecret: false);

    private async ValueTask AuthenticateAsync(BaseValidatingContext handlerContext, string? clientId, string? secret, bool requireSecret)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var assertion = ClientProof.IsAssertion(handlerContext.Transaction.Request);
        var verified = handlerContext.Transaction.GetProperty<ProcessAuthenticationContext>(typeof(ProcessAuthenticationContext).FullName!) is not null;
        if (!assertion && verified)
        {
            return; // the second look is for assertions only; a secret was judged at the first
        }

        var application = string.IsNullOrEmpty(clientId) ? null : await clients.FindAsync(organization, clientId, handlerContext.CancellationToken);
        if (assertion && !verified)
        {
            if (application is not null)
            {
                await mirror.EnsureAsync(organization, application, handlerContext.CancellationToken);
            }

            return;
        }

        var ok = application is not null
            && (application.IsConfidential
                ? await proof.AuthenticateAsync(handlerContext.Transaction, organization, application.ClientId, secret, handlerContext.CancellationToken) is not null
                : !requireSecret && string.IsNullOrEmpty(secret) && !assertion);
        if (!ok)
        {
            handlerContext.Reject(Errors.InvalidClient, "The client authentication failed.");
            return;
        }

        await mirror.EnsureAsync(organization, application!, handlerContext.CancellationToken);

        // Introspection only (a client that revokes is not a resource server asking about every request), once the secret is verified.
        if (requireSecret)
        {
            var http = handlerContext.Transaction.GetHttpRequest()?.HttpContext ?? throw new InvalidOperationException("No HTTP request to limit.");
            var decision = await limits.IntrospectionAsync(organization, application!.ClientId, handlerContext.CancellationToken);
            if (!decision.Allowed)
            {
                RequestLimits.Refuse(handlerContext, http, decision.RetryAfter, "Too many introspection requests. Try again later.");
            }
        }
    }
}

/// <summary>
/// AS-OID-04, second half: a refresh token that was already redeemed is being presented (reuse). OpenIddict revokes the family; this also ends the SSO session the family was created
/// under, with every other family of that session (FR-OID-007) and a logout notice to its applications, so the thief and the owner both have to sign in again. Runs after the token was decrypted and before OpenIddict's own entry check rejects it.
/// </summary>
public sealed class EndSessionOnRefreshReuse(
    IOrganizationContextAccessor context,
    IOpenIddictTokenManager tokens,
    IServiceProvider services,
    Stores.ProtocolDbContext db,
    Synvro.Modules.Protocol.Contracts.ISessionTokenRevoker revoker,
    IProtocolClientDirectory clients,
    TimeProvider time) : IOpenIddictServerHandler<ValidateTokenContext>
{
    /// <summary>Between OpenIddict's <c>ValidateIdentityModelToken</c> and <c>ValidateTokenEntry</c>.</summary>
    public const int Order = -2_147_371_649;

    private static readonly System.Diagnostics.Metrics.Meter Meter = new("Synvro.Protocol");

    // FR-OPS-003: a redeemed refresh token presented again is a sign of theft. No labels.
    private static readonly System.Diagnostics.Metrics.Counter<long> Reuses = Meter.CreateCounter<long>("synvro.protocol.refresh_reuse.total", description: "Refresh tokens presented again after they were redeemed");

    public async ValueTask HandleAsync(ValidateTokenContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        if (handlerContext.Principal is not { } principal || principal.GetTokenType() != TokenTypeIdentifiers.RefreshToken || principal.GetTokenId() is not { } tokenId
            || context.Current is not { } current || services.GetService(typeof(ISessionService)) is not ISessionService sessions
            || await tokens.FindByIdAsync(tokenId, handlerContext.CancellationToken) is not { } token
            || await tokens.HasStatusAsync(token, Statuses.Redeemed, handlerContext.CancellationToken) is false)
        {
            return;
        }

        Reuses.Add(1);
        if (principal.GetAuthorizationId() is { } authorizationId && Guid.TryParse(authorizationId, out var id))
        {
            var sessionId = await db.Set<Stores.OidcAuthorization>().Where(a => a.Id == id).Select(a => a.SessionId).SingleOrDefaultAsync(handlerContext.CancellationToken);
            if (sessionId is { } session)
            {
                await sessions.RevokeByIdAsync(current.OrganizationId.Value, session, handlerContext.CancellationToken);
                await revoker.RevokeForSessionAsync(current.OrganizationId.Value, session, handlerContext.CancellationToken);
            }
        }

        // After the session is ended, so that a record that cannot be stored never leaves the thief signed in.
        await RecordAsync(current.OrganizationId.Value, principal, handlerContext.Request?.ClientId, handlerContext.CancellationToken);
    }

    /// <summary>FR-AUD-005: the reuse is on record against the person, naming the application that presented the token, never the token. The store raises the security event from it.</summary>
    private async Task RecordAsync(Guid organization, System.Security.Claims.ClaimsPrincipal principal, string? clientId, CancellationToken cancellationToken)
    {
        var application = clientId is null ? null : (await clients.FindAsync(organization, clientId, cancellationToken))?.ApplicationId;
        Guid? user = Guid.TryParse(principal.GetClaim(Claims.Subject), out var subject) ? subject : null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await OutboxAudit.AppendAsync(
            (NpgsqlConnection)db.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction(),
            organization,
            new AuditEntry("token.refresh.reuse", application is null ? "anonymous" : "client", application, user is null ? null : "user", user) { Outcome = AuditEntry.Failed },
            services.GetService(typeof(ICorrelationContext)) is ICorrelationContext correlation ? correlation.Id : Guid.CreateVersion7().ToString("N"),
            time.GetUtcNow(),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}

/// <summary>
/// FR-SES-013, AS-SES-26: a person's access or refresh token from a sign-in before the organization signed everyone out is refused where it is validated (introspection, userinfo,
/// refresh), from the moment the gate is set, not when the Worker's sweep has revoked its row. Whole seconds, as the <c>auth_time</c> claim has no more. Machine clients' tokens carry
/// no <c>auth_time</c> and are untouched. (The admin API applies the same rule in <c>AdminBearer</c>.)
/// </summary>
public sealed class SignOutGateOnTokens(IOrganizationContextAccessor context, IServiceProvider services) : IOpenIddictServerHandler<ValidateTokenContext>
{
    /// <summary>Just after <see cref="EndSessionOnRefreshReuse"/>, before OpenIddict's own entry check.</summary>
    public const int Order = EndSessionOnRefreshReuse.Order + 1;

    public async ValueTask HandleAsync(ValidateTokenContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        if (handlerContext.IsRejected || handlerContext.Principal is not { } principal
            || principal.GetTokenType() is not (TokenTypeIdentifiers.AccessToken or TokenTypeIdentifiers.RefreshToken)
            || AdminBearer.AuthTimeOf(principal) is not { } authTime
            || context.Current is not { } current
            || services.GetService(typeof(ISessionService)) is not ISessionService sessions
            || await sessions.SignedOutBeforeAsync(current.OrganizationId.Value, handlerContext.CancellationToken) is not { } signedOut)
        {
            return;
        }

        if (authTime < DateTimeOffset.FromUnixTimeSeconds(signedOut.ToUnixTimeSeconds()))
        {
            handlerContext.Reject(Errors.InvalidToken, "The token was issued before everyone was signed out.");
        }
    }
}

/// <summary>
/// FR-SES-002, AS-SES-19 (G-27): a refresh token whose sign-in session is past the organization's session lifetime is refused where it is validated, so introspection says "inactive" as the
/// refresh grant already refuses it. Access tokens are not touched: they were issued with the time left of the session as their lifetime and end by themselves. A refresh token whose
/// session cannot be found is refused, as at issue.
/// </summary>
public sealed class SessionLifetimeGateOnRefreshTokens(IOrganizationContextAccessor context, IServiceProvider services, Stores.ProtocolDbContext db) : IOpenIddictServerHandler<ValidateTokenContext>
{
    /// <summary>Right after <see cref="SignOutGateOnTokens"/>, before OpenIddict's own entry check.</summary>
    public const int Order = SignOutGateOnTokens.Order + 1;

    public async ValueTask HandleAsync(ValidateTokenContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        if (handlerContext.IsRejected || handlerContext.Principal is not { } principal
            || principal.GetTokenType() is not TokenTypeIdentifiers.RefreshToken
            || !Guid.TryParse(principal.GetAuthorizationId(), out var authorizationId)
            || context.Current is not { } current
            || services.GetService(typeof(ISessionService)) is not ISessionService sessions)
        {
            return;
        }

        var sessionId = await db.Set<Stores.OidcAuthorization>().Where(a => a.Id == authorizationId).Select(a => a.SessionId).SingleOrDefaultAsync(handlerContext.CancellationToken);
        if (sessionId is not { } session || !await sessions.IsWithinLifetimeAsync(current.OrganizationId.Value, session, handlerContext.CancellationToken))
        {
            handlerContext.Reject(Errors.InvalidToken, "The sign-in this token belongs to has passed its lifetime.");
        }
    }
}

/// <summary>FR-APP-010, AS-OID-27: an ID token is signed with the algorithm of the application it is for. Access tokens and everything else keep the organization's first key, ES256.</summary>
public sealed class SignWithTheApplicationsAlgorithm(IOrganizationContextAccessor context, IProtocolClientDirectory directory) : IOpenIddictServerHandler<OpenIddictServerEvents.GenerateTokenContext>
{
    public static readonly int Order = OpenIddictServerHandlers.Protection.AttachSecurityCredentials.Descriptor.Order + 1;

    public async ValueTask HandleAsync(OpenIddictServerEvents.GenerateTokenContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        if (handlerContext.TokenType != OpenIddictConstants.TokenTypeIdentifiers.IdentityToken)
        {
            return;
        }

        var current = context.Current ?? throw new OrganizationContextMissingException();
        var client = handlerContext.ClientId ?? handlerContext.Principal.GetPresenters().FirstOrDefault();
        var application = string.IsNullOrEmpty(client) ? null : await directory.FindAsync(current.OrganizationId.Value, client, handlerContext.CancellationToken);
        if (application is null || application.IdTokenSigningAlg == SecurityAlgorithms.EcdsaSha256)
        {
            return;
        }

        // No fallback: without a key of the chosen algorithm the request fails.
        handlerContext.SigningCredentials = handlerContext.Options.SigningCredentials.FirstOrDefault(c => c.Algorithm == application.IdTokenSigningAlg)
            ?? throw new Synvro.Modules.KeyLifecycle.Contracts.KeysUnavailableException("The organization has no key of the application's signing algorithm.");
    }
}
