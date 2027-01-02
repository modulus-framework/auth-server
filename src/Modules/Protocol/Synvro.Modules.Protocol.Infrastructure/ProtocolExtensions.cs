using Synvro.Modules.Authorization.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Synvro.Modules.Protocol.Infrastructure.Stores;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Synvro.BuildingBlocks.Web.RateLimiting;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <param name="RequireHttps">Production: true. Only tests (TestServer) turn it off.</param>
/// <param name="RefreshTokenLifetime">Default 30 days.</param>
/// <param name="AccessTokenLifetime">Default 10 minutes (plan section 5); per-application settings within ceilings come with FR-OID-005.</param>
/// <summary>
/// <paramref name="AdminOrganizationPerMinute"/>: admin API requests a minute for the whole organization, all principals together (FR-API-004, AS-API-10; 3,000 unless the operator sets
/// <c>Protocol:AdminRequestsPerOrganizationPerMinute</c>, 1 to 1,000,000).
/// </summary>
public sealed record ProtocolOptions(bool RequireHttps = true, TimeSpan? AccessTokenLifetime = null, TimeSpan? RefreshTokenLifetime = null, int AdminOrganizationPerMinute = ProtocolOptions.DefaultAdminOrganizationPerMinute)
{
    public const int DefaultAdminOrganizationPerMinute = 3000;
}

public static class ProtocolExtensions
{
    private static readonly string[] ClientAuthenticatedEndpoints = ["token", "introspection", "revocation"];

    /// <summary>
    /// Registers module 007 on OpenIddict (the only project allowed to reference it, Constitution III). First slice: discovery, JWKS and client credentials per organization.
    /// Degraded mode (no OpenIddict stores) is used until module 008 provides applications and the token stores of FR-OID-008.
    /// </summary>
    public static IServiceCollection AddProtocolModule(this IServiceCollection services, ProtocolOptions? options = null)
    {
        services.AddSingleton(ProtocolPersonalData.Step);
        ArgumentNullException.ThrowIfNull(services);
        options ??= new ProtocolOptions();
        if (options.AdminOrganizationPerMinute is < 1 or > 1_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Protocol:AdminRequestsPerOrganizationPerMinute must be between 1 and 1000000.");
        }
        services.AddSingleton(options);
        services.AddAdminBearer();
        services.TryAddSingleton<IOrganizationKeyProvider, InMemoryOrganizationKeyProvider>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<LogoutTokenFactory>();
        services.TryAddSingleton<IProtocolClientDirectory, DenyAllClientDirectory>();
        services.TryAddSingleton<IResourceDirectory, NoResourceDirectory>();
        services.TryAddSingleton<IScopeClaimDirectory, NoScopeClaimDirectory>();
        services.TryAddSingleton<IScopeRequirements, NoScopeRequirements>();
        services.TryAddSingleton<Synvro.Modules.UsersCredentials.Contracts.IUserProfileReader, DenyAllProfileReader>();
        services.AddSingleton<OrganizationOptionsCache>();
        services.AddSingleton(ProtocolMigrations.Source);
        services.AddSingleton(ProtocolErasure.Step);
        services.AddDbContext<ProtocolDbContext>((sp, db) => db
            .UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>())
            .UseOpenIddict<OidcApplication, OidcAuthorization, OidcScope, OidcToken, Guid>()
            .AddInterceptors(new OrganizationConnectionInterceptor()));
        services.AddScoped<ApplicationMirror>();
        services.AddScoped<ClientProof>();
        services.AddSharedRateLimiting(); // the host registers the counter store
        services.AddScoped<ClientAuthenticationAttempt>();
        services.AddScoped<RequestLimits>();
        services.AddZeroAtStart(LimitClientAuthentication.PublishZero);
        services.AddScoped<SessionTokenRevoker>();
        services.AddScoped<ISessionTokenRevoker>(sp => sp.GetRequiredService<SessionTokenRevoker>());
        services.AddScoped<IUserTokenRevoker>(sp => sp.GetRequiredService<SessionTokenRevoker>());
        services.AddScoped<IUserApplicationTokenRevoker>(sp => sp.GetRequiredService<SessionTokenRevoker>());
        services.AddScoped<IOrganizationTokenRevoker>(sp => sp.GetRequiredService<SessionTokenRevoker>());
        services.AddScoped<IClientTokenRevoker>(sp => sp.GetRequiredService<SessionTokenRevoker>());
        services.AddScoped<ITenantTokenSignOut, TenantTokenSignOut>();
        var openIddict = services.AddOpenIddict();
        openIddict.AddCore(core => core.UseEntityFrameworkCore().UseDbContext<ProtocolDbContext>().ReplaceDefaultEntities<OidcApplication, OidcAuthorization, OidcScope, OidcToken, Guid>());
        openIddict.AddServer(server =>
        {
            server.SetConfigurationEndpointUris("/.well-known/openid-configuration")
                .SetJsonWebKeySetEndpointUris("/connect/jwks")
                .SetTokenEndpointUris("/connect/token")
                .SetUserInfoEndpointUris("/connect/userinfo")
                .SetIntrospectionEndpointUris("/connect/introspect")
                .SetRevocationEndpointUris("/connect/revoke")
                .SetEndSessionEndpointUris("/connect/logout");
            server.SetAuthorizationEndpointUris("/connect/authorize");
            server.AllowClientCredentialsFlow().AllowAuthorizationCodeFlow().AllowRefreshTokenFlow();
            // Refresh tokens rotate on every use; a second use of the same token is reuse and revokes the whole family at once (AS-OID-04), so no leeway.
            server.SetRefreshTokenLifetime(options.RefreshTokenLifetime ?? TimeSpan.FromDays(30)).SetRefreshTokenReuseLeeway(TimeSpan.Zero);
            // Client authentication, grants, scopes and redirect URIs are enforced from module 008's data by our own handlers; OpenIddict's per-application permission and secret checks are off.
            server.IgnoreEndpointPermissions().IgnoreGrantTypePermissions().IgnoreResponseTypePermissions().IgnoreScopePermissions();
            // PKCE is mandatory for every client and S256 is the only method (AS-OID-02); implicit, hybrid and password stay disabled (AS-OID-03).
            // PKCE is required per application (ValidateClientPolicy, FR-APP-010), not for the server as a whole.
            server.Configure(o => o.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
            // Discovery names what works (FR-OID-001): clients and the conformance suite read it. The standard claim scopes of FR-OID-004 and their claims; scopes of resources are per organization and not listed.
            server.RegisterScopes(Scopes.Profile, Scopes.Email, ClaimScopes.Roles, ClaimScopes.Permissions, ClaimScopes.Groups);
            server.RegisterClaims(Claims.Name, Claims.PreferredUsername, Claims.Locale, Claims.Zoneinfo, Claims.Email, Claims.EmailVerified, Claims.AuthenticationContextReference,
                ClaimScopes.Roles, ClaimScopes.Permissions, ClaimScopes.Groups);
            server.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(handler => handler.UseInlineHandler(context =>
            {
                context.Metadata["acr_values_supported"] = System.Text.Json.JsonSerializer.SerializeToElement(new[] { Synvro.Modules.Protocol.Contracts.AcrValues.SingleFactor, Synvro.Modules.Protocol.Contracts.AcrValues.MultiFactor });
                return default;
            }));
            // private_key_jwt (FR-APP-002): the algorithms a registered key may sign an assertion with, as discovery states them.
            server.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(handler => handler.UseInlineHandler(context =>
            {
                var algorithms = System.Text.Json.JsonSerializer.SerializeToElement(ClientProof.Algorithms);
                foreach (var endpoint in ClientAuthenticatedEndpoints)
                {
                    context.Metadata[$"{endpoint}_endpoint_auth_signing_alg_values_supported"] = algorithms;
                }

                return default;
            }));
            server.SetAuthorizationCodeLifetime(TimeSpan.FromSeconds(60));
            server.SetAccessTokenLifetime(options.AccessTokenLifetime ?? TimeSpan.FromMinutes(10));
            server.DisableAccessTokenEncryption();

            // Placeholders so OpenIddict's own option validation passes at start-up; replaced per organization by OrganizationServerOptionsMonitor.
            server.AddEphemeralSigningKey().AddEphemeralEncryptionKey();
            // Scopes are per organization and per application (module 008), not a static registry: ValidateTokenRequest enforces them against the client's allowed scopes.
            server.DisableScopeValidation();
            // Client type and secret are checked by module 008 through ValidateTokenRequest (the mirrored rows carry no secret), so OpenIddict's own two checks are removed.
            server.RemoveEventHandler(OpenIddictServerHandlers.ValidateClientType.Descriptor);
            server.RemoveEventHandler(OpenIddictServerHandlers.ValidateClientSecret.Descriptor);
            // Post-logout redirect URIs are module 008 data, matched exactly by the end-session endpoint (not by the mirrored rows, which can be stale).
            server.RemoveEventHandler(OpenIddictServerHandlers.Session.ValidateClientPostLogoutRedirectUri.Descriptor);
            var aspNet = server.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableUserInfoEndpointPassthrough().EnableEndSessionEndpointPassthrough();
            if (!options.RequireHttps)
            {
                aspNet.DisableTransportSecurityRequirement();
            }

            server.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(b => b.UseInlineHandler(context =>
            {
                // OIDC Back-Channel Logout 1.0 section 2.1; every logout token carries a sid.
                context.Metadata["backchannel_logout_supported"] = true;
                context.Metadata["backchannel_logout_session_supported"] = true;
                return default;
            }));
            // Failed client authentication is limited and audited: asked before any step looks at the client, settled before the answer is written.
            server.AddEventHandler<ValidateTokenRequestContext>(b => b.UseSingletonHandler<ReadClientIdFromAssertion>().SetOrder(ReadClientIdFromAssertion.Order));
            server.AddEventHandler<ValidateIntrospectionRequestContext>(b => b.UseSingletonHandler<ReadClientIdFromAssertion>().SetOrder(ReadClientIdFromAssertion.Order));
            server.AddEventHandler<ValidateRevocationRequestContext>(b => b.UseSingletonHandler<ReadClientIdFromAssertion>().SetOrder(ReadClientIdFromAssertion.Order));
            server.AddEventHandler<ValidateTokenRequestContext>(b => b.UseScopedHandler<LimitClientAuthentication>().SetOrder(LimitClientAuthentication.Order));
            server.AddEventHandler<ValidateIntrospectionRequestContext>(b => b.UseScopedHandler<LimitClientAuthentication>().SetOrder(LimitClientAuthentication.Order));
            server.AddEventHandler<ValidateRevocationRequestContext>(b => b.UseScopedHandler<LimitClientAuthentication>().SetOrder(LimitClientAuthentication.Order));
            // The admin API validates its tokens as a userinfo request: after OpenIddict has set the status and the header, the refusal gets its problem body.
            server.AddEventHandler<ApplyUserInfoResponseContext>(b => b.UseInlineHandler(AdminBearer.WriteRefusalProblemAsync)
                .SetOrder(OpenIddictServerAspNetCoreHandlers.AttachWwwAuthenticateHeader<ApplyUserInfoResponseContext>.Descriptor.Order + 500));
            server.AddEventHandler<ApplyTokenResponseContext>(b => b.UseScopedHandler<SettleClientAuthentication>().SetOrder(LimitClientAuthentication.Order));
            server.AddEventHandler<ApplyIntrospectionResponseContext>(b => b.UseScopedHandler<SettleClientAuthentication>().SetOrder(LimitClientAuthentication.Order));
            server.AddEventHandler<ApplyRevocationResponseContext>(b => b.UseScopedHandler<SettleClientAuthentication>().SetOrder(LimitClientAuthentication.Order));
            // The request limits of the security baseline: authorization requests here, token requests in ValidateTokenRequest, the admin API in UseAdminBearer.
            server.AddEventHandler<ValidateAuthorizationRequestContext>(b => b.UseScopedHandler<LimitAuthorizationRequests>().SetOrder(LimitClientAuthentication.Order));
            server.AddEventHandler<ValidateAuthorizationRequestContext>(b => b.UseScopedHandler<MirrorApplication>().SetOrder(MirrorApplication.AuthorizationOrder));
            server.AddEventHandler<ValidateTokenRequestContext>(b => b.UseScopedHandler<MirrorApplication>().SetOrder(MirrorApplication.TokenOrder));
            server.AddEventHandler<ValidateAuthorizationRequestContext>(b => b.UseScopedHandler<ValidateClientAndRedirectUri>().SetOrder(ValidateClientAndRedirectUri.Order));
            server.AddEventHandler<ValidateAuthorizationRequestContext>(b => b.UseScopedHandler<ValidateClientPolicy>());
            // Our refusal of request objects replaces OpenIddict's, which answers before the redirect address is checked and so cannot tell the client (AS-OID-13).
            server.RemoveEventHandler(OpenIddictServerHandlers.Authentication.ValidateRequestParameter.Descriptor);
            server.RemoveEventHandler(OpenIddictServerHandlers.Authentication.ValidateRequestUriParameter.Descriptor);
            server.AddEventHandler<ValidateAuthorizationRequestContext>(b => b.UseSingletonHandler<RefuseRequestObjects>().SetOrder(RefuseRequestObjects.Order));
            server.AddEventHandler<OpenIddictServerEvents.ApplyAuthorizationResponseContext>(b => b.UseSingletonHandler<ReturnErrorsToTheClient>().SetOrder(ReturnErrorsToTheClient.Order));
            server.AddEventHandler<ValidateIntrospectionRequestContext>(b => b.UseScopedHandler<AuthenticateIntrospectionClient>().SetOrder(AuthenticateIntrospectionClient.Order));
            server.AddEventHandler<ValidateRevocationRequestContext>(b => b.UseScopedHandler<AuthenticateIntrospectionClient>().SetOrder(AuthenticateIntrospectionClient.Order));
            server.AddEventHandler<ValidateIntrospectionRequestContext>(b => b.UseScopedHandler<AuthenticateIntrospectionClient>().SetOrder(AuthenticateIntrospectionClient.AssertionOrder));
            server.AddEventHandler<ValidateRevocationRequestContext>(b => b.UseScopedHandler<AuthenticateIntrospectionClient>().SetOrder(AuthenticateIntrospectionClient.AssertionOrder));
            // A client's revocation is saved together with its audit record: our step replaces the one that would save the revocation by itself.
            server.RemoveEventHandler(OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor);
            server.AddEventHandler<HandleRevocationRequestContext>(b => b.UseScopedHandler<RevokeTokenWithAudit>().SetOrder(OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor.Order));
            server.AddEventHandler<ValidateTokenRequestContext>(b => b.UseScopedHandler<ValidateTokenRequest>());
            server.AddEventHandler<OpenIddictServerEvents.GenerateTokenContext>(b => b.UseScopedHandler<SignWithTheApplicationsAlgorithm>().SetOrder(SignWithTheApplicationsAlgorithm.Order));
            // Resources (owner decision 2026-12-08): no resource parameter in R1; a resource's introspection client is answered (replaces OpenIddict's authorized-party step).
            server.AddEventHandler<OpenIddictServerEvents.ProcessSignInContext>(b => b.UseScopedHandler<ResourceAudiences>().SetOrder(ResourceAudiences.Order));
            server.AddEventHandler<OpenIddictServerEvents.ProcessSignInContext>(b => b.UseScopedHandler<ChosenTokenLifetimes>().SetOrder(ChosenTokenLifetimes.Order));
            server.AddEventHandler<ValidateAuthorizationRequestContext>(b => b.UseSingletonHandler<RefuseResourceParameter>().SetOrder(RefuseResourceParameter.AuthorizationOrder));
            server.AddEventHandler<ValidateTokenRequestContext>(b => b.UseSingletonHandler<RefuseResourceParameter>().SetOrder(RefuseResourceParameter.TokenOrder));
            server.RemoveEventHandler(OpenIddictServerHandlers.Introspection.ValidateAuthorizedParty.Descriptor);
            server.AddEventHandler<ValidateIntrospectionRequestContext>(b => b.UseScopedHandler<AuthorizeIntrospectingParty>().SetOrder(AuthorizeIntrospectingParty.Order));
            server.AddEventHandler<OpenIddictServerEvents.HandleIntrospectionRequestContext>(b => b.UseSingletonHandler<AttachResourceScopes>().SetOrder(AttachResourceScopes.Order));
            server.AddEventHandler<HandleTokenRequestContext>(b => b.UseScopedHandler<HandleTokenRequest>());
            server.AddEventHandler<ValidateTokenContext>(b => b.UseScopedHandler<EndSessionOnRefreshReuse>().SetOrder(EndSessionOnRefreshReuse.Order));
            server.AddEventHandler<ValidateTokenContext>(b => b.UseScopedHandler<SignOutGateOnTokens>().SetOrder(SignOutGateOnTokens.Order));
            server.AddEventHandler<ValidateTokenContext>(b => b.UseScopedHandler<SessionLifetimeGateOnRefreshTokens>().SetOrder(SessionLifetimeGateOnRefreshTokens.Order));
        });
        services.AddScoped<OrganizationServerOptionsMonitor>();
        services.AddScoped<IOptionsMonitor<OpenIddictServerOptions>>(sp => sp.GetRequiredService<OrganizationServerOptionsMonitor>());
        return services;
    }

    /// <summary>Adds the OpenIddict request handler. Call after organization resolution and routing.</summary>
    private static bool ContainsKeysUnavailable(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is Synvro.Modules.KeyLifecycle.Contracts.KeysUnavailableException)
            {
                return true;
            }
        }

        return false;
    }

    public static IApplicationBuilder UseProtocol(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Defense in depth behind organization resolution (module 001): without an organization context OpenIddict is never reached, so it cannot build options for nobody.
        app.Use(async (http, next) =>
        {
            if (http.RequestServices.GetRequiredService<Synvro.BuildingBlocks.Application.Commands.IOrganizationContextAccessor>().Current is null)
            {
                // Paths that organization resolution lets through without an organization (health, metrics, first-run setup) are not protocol requests: pass them on.
                var path = http.Request.Path;
                if (path.StartsWithSegments("/health") || path.StartsWithSegments("/metrics") || http.RequestServices.GetServices<Synvro.BuildingBlocks.Infrastructure.Http.IOrganizationResolutionExemption>().Any(e => e.Exempts(path)))
                {
                    await next(http);
                    return;
                }

                http.Response.StatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status421MisdirectedRequest;
                return;
            }

            await next(http);
        });
        // UseAuthentication is called inside the branch below, whose builder is a copy, so the host would add a second, unconditional authentication middleware at the end of the
        // pipeline. That one would reach OpenIddict for organization-less requests. This is the marker ASP.NET Core itself sets (AuthAppBuilderExtensions).
        app.Properties["__AuthenticationMiddlewareSet"] = true;
        // Requests that passed above without an organization (health, metrics, setup) skip the OpenIddict stack, which cannot build its options for nobody.
        return app.UseWhen(
            http => http.RequestServices.GetRequiredService<Synvro.BuildingBlocks.Application.Commands.IOrganizationContextAccessor>().Current is not null,
            branch =>
            {
            // CORS first: a preflight is answered here, before OpenIddict, which takes no OPTIONS (FR-APP-003, AS-APP-06).
            branch.UseMiddleware<CorsMiddleware>();
            // OpenBao down, sealed or too slow, or an organization without a signing key: issuance answers 503 at once, with no fallback to weaker crypto (AS-KEY-10).
            branch.Use(async (http, next) =>
            {
                try
                {
                    await next(http);
                }
                catch (Exception ex) when (!http.Response.HasStarted && ContainsKeysUnavailable(ex))
                {
                    http.Response.Headers.Clear();
                    http.Response.StatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status503ServiceUnavailable;
                    http.Response.Headers.RetryAfter = "5";
                    http.Response.Headers.CacheControl = "no-store";
                    http.Response.ContentType = "application/problem+json";
                    await Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(http.Response, "{\"type\":\"about:blank\",\"title\":\"Signing keys are unavailable\",\"status\":503,\"code\":\"keys.unavailable\"}");
                }
            });
            // The admin API (FR-API-002) is not an OpenIddict endpoint, so its bearer token is validated by the server stack as if it were presented at userinfo: same keys, same store checks.
            // A request that ends in a failure of ours gives back its pending place in the client authentication limit here, not whenever its services happen to be disposed.
            branch.Use(async (http, next) =>
            {
                try
                {
                    await next(http);
                }
                finally
                {
                    await http.RequestServices.GetRequiredService<ClientAuthenticationAttempt>().ReleaseAsync();
                }
            });
            branch.UseAdminBearerRewrite();
            branch.UseAuthentication();
            branch.UseAdminBearer();
            branch.UseEvaluateBearer();
            branch.UseAccountBearer();
            });
    }
}
