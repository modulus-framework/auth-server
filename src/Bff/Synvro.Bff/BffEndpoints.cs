using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using System.Threading.RateLimiting;
using Synvro.BuildingBlocks.Web.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Web;

namespace Synvro.Bff;

/// <summary>The organization whose Console a request is for, and the origin the Console has there.</summary>
public sealed record BffTenant(Guid OrganizationId, bool IsPlatform, Uri Origin)
{
    public string OriginText => Origin.GetLeftPart(UriPartial.Authority);

    public string RedirectUri(BffProfile profile) => OriginText + profile.CallbackPath;
}

/// <summary>The secrets of the organizations' confidential sign-in clients (AS-PLT-21, FR-APP-008). The host reads them from the vault.</summary>
public interface IBffClientSecret
{
    /// <summary>The secret of that organization's client, or null when it cannot be read. There is no sign-in without it.</summary>
    Task<string?> GetAsync(BffTenant tenant, CancellationToken cancellationToken);

    /// <summary>The token endpoint refused a sign-in: read the secret again next time (it may have been replaced).</summary>
    void Forget(BffTenant tenant);
}

/// <summary>Which organization is the Platform Organization. Null until first-run setup, and then there is no Console anywhere.</summary>
public interface IBffOrganization
{
    Task<Guid?> IdAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The backend-for-frontend of the Identity Console (FR-CON-001, ADR-007, spec 017 contract). It signs the administrator in with the authorization code flow and PKCE, keeps the tokens on the
/// server, gives the browser only a <c>__Host-</c> cookie, and forwards <c>/bff/api/*</c> to <c>/admin/v1/*</c> with the access token. The API stays the only authority on what is allowed.
/// </summary>
public static class BffEndpoints
{
    public const string BackchannelClient = "bff-backchannel";
    public const int SignInPermits = 60;
    private const string SignInRateLimit = "bff-sign-in";
    private static readonly TimeSpan SignInWindow = TimeSpan.FromMinutes(10);
    private const string ProxyPrefix = "/bff/api";
    private static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(10);

    public static IServiceCollection AddSynvroBff(this IServiceCollection services, BffOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(options);
        return AddCore(services);
    }

    /// <summary>The Account Portal's BFF (spec 018): its own settings, the same sign-in, session and request checks. The host also registers <see cref="IAccountPortalClients"/> and <see cref="IBffOrganization"/>.</summary>
    public static IServiceCollection AddSynvroAccountBff(this IServiceCollection services, BffOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(new AccountBffOptions(options));
        return AddCore(services);
    }

    private static IServiceCollection AddCore(IServiceCollection services)
    {
        // Both profiles share the store, the limit and the back channel; whichever is added first registers them.
        if (services.Any(d => d.ServiceType == typeof(IBffSessionStore)))
        {
            return services;
        }

        services.AddSingleton(BffMigrations.Source);
        services.AddSingleton(BffErasure.Step);
        services.AddSingleton<IBffSessionStore, PostgresBffSessionStore>();
        // Starting and finishing a sign-in costs a redirect chain and a token exchange: limited per client address in each organization, apart from the budget of the auth pages. Counted in
        // the shared store the host registers (ADR-009). The host must call UseRateLimiter.
        services.AddSharedRateLimiting();
        services.Configure<RateLimiterOptions>(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(SignInRateLimit, context => context.RequestServices.SharedPartition(
                SignInRateLimit,
                context.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current?.OrganizationId.Value.ToString() ?? "none",
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                new RateRule(SignInPermits, SignInWindow)));
        });
        services.AddHttpClient(BackchannelClient, client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        return services;
    }

    /// <summary>
    /// Turns an allowed <c>/bff/api/*</c> request into the admin API request it stands for. It must run after organization resolution and <b>before</b> routing and bearer validation, so that
    /// the API sees an ordinary bearer request and applies every rule it applies to anyone else.
    /// </summary>
    public static IApplicationBuilder UseSynvroBffProxy(this IApplicationBuilder app) => app.UseBffProxy(BffProfile.Console);

    /// <summary>The same for the Account Portal: <c>/account/bff/api/*</c> becomes <c>/account/v1/*</c>. Before routing and bearer validation, as the Console's.</summary>
    public static IApplicationBuilder UseSynvroAccountBffProxy(this IApplicationBuilder app) => app.UseBffProxy(BffProfile.Account);

    private static IApplicationBuilder UseBffProxy(this IApplicationBuilder app, BffProfile profile) =>
        app.Use(async (http, next) =>
        {
            if (!http.Request.Path.StartsWithSegments(profile.ProxyPrefix, StringComparison.Ordinal, out var rest))
            {
                await next(http);
                return;
            }

            if (await TenantAsync(http, profile) is not { } tenant)
            {
                await WriteAsync(http, Results.NotFound());
                return;
            }

            var organization = tenant.OrganizationId;
            var safe = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method);
            if (!BffRequest.FromOwnOrigin(http.Request, tenant))
            {
                await WriteAsync(http, Problem(Error.Forbidden("csrf.invalid", "The request does not come from the " + profile.Name + ".")));
                return;
            }

            if (await SessionAsync(http, profile, organization) is not { } current)
            {
                await WriteAsync(http, Unauthenticated());
                return;
            }

            if (!safe && !BffRequest.Same(http.Request.Headers[BffRequest.CsrfHeader], current.Session.CsrfToken))
            {
                await WriteAsync(http, Problem(Error.Forbidden("csrf.invalid", "The antiforgery token is missing or wrong.")));
                return;
            }

            if (!rest.HasValue || rest.Value!.Length < 2 || rest.Value.Split('/').Any(s => s is "." or "..") || rest.Value.Contains('\\', StringComparison.Ordinal) || rest.Value.Contains("//", StringComparison.Ordinal))
            {
                await WriteAsync(http, Results.NotFound());
                return;
            }

            // Nothing of the browser's own credentials goes further: its cookies and antiforgery token are dropped and any Authorization header it sent is replaced.
            http.Request.Path = new PathString(profile.ApiTarget).Add(rest);
            http.Request.Headers.Remove("Cookie");
            http.Request.Headers.Remove(BffRequest.CsrfHeader);
            http.Request.Headers.Authorization = "Bearer " + current.Session.AccessToken;
            http.Response.OnStarting(() =>
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers.Remove("Set-Cookie");
                return Task.CompletedTask;
            });
            await next(http);

            // The API no longer accepts the token (revoked because the person was suspended or signed out elsewhere, or expired): the Console session is over too.
            if (http.Response.StatusCode == StatusCodes.Status401Unauthorized)
            {
                await Store(http).RemoveAsync(profile.Name, organization, current.IdHash, CancellationToken.None);
            }
        });

    public static IEndpointRouteBuilder MapSynvroBff(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapBff(BffProfile.Console);
    }

    /// <summary>Sign-in, callback, sign-out and user of the Account Portal (spec 018 proposal D3).</summary>
    public static IEndpointRouteBuilder MapSynvroAccountBff(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapBff(BffProfile.Account);
    }

    private static IEndpointRouteBuilder MapBff(this IEndpointRouteBuilder endpoints, BffProfile profile)
    {
        endpoints.MapGet(profile.PathPrefix + "/login", async (HttpContext http, string? returnTo, bool? reauthenticate) => await LoginAsync(http, profile, returnTo, reauthenticate)).RequireRateLimiting(SignInRateLimit);
        endpoints.MapGet(profile.CallbackPath, async (HttpContext http, string? code, string? state) => await CallbackAsync(http, profile, code, state)).RequireRateLimiting(SignInRateLimit);
        endpoints.MapGet(profile.PathPrefix + "/logout", (Delegate)(async (HttpContext http) => await LogoutAsync(http, profile)));
        endpoints.MapGet(profile.PathPrefix + "/user", (Delegate)(async (HttpContext http) => await UserAsync(http, profile)));
        return endpoints;
    }

    private static async Task<IResult> LoginAsync(HttpContext http, BffProfile profile, string? returnTo, bool? reauthenticate)
    {
        var options = profile.Options(http.RequestServices);
        if (await TenantAsync(http, profile) is not { } tenant)
        {
            return Results.NotFound();
        }

        if (await ClientIdAsync(http, profile, options, tenant) is not { } clientId)
        {
            return Problem(Error.Unavailable("bff.client_unavailable", "Sign-in is not available. Try again later."));
        }

        var organization = tenant.OrganizationId;
        var pending = new PendingSignIn(BffRequest.Random(), BffRequest.Random(), BffRequest.Random(), BffRequest.SafeReturnTo(profile, returnTo), Now(http) + SignInLifetime);
        var sealedPending = Seal.Protect(options.SessionKey, pending, BffRequest.SignInContext(profile, organization));
        // Lax, not Strict: the callback is reached by a redirect, and some browsers withhold Strict cookies when the chain of redirects passed through another site.
        http.Response.Cookies.Append(profile.SignInCookie, BffRequest.Base64Url(sealedPending), BffRequest.Cookie(SignInLifetime, SameSiteMode.Lax));
        http.Response.Headers.CacheControl = "no-store";
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = tenant.RedirectUri(profile),
            ["scope"] = profile.Scope,
            ["state"] = pending.State,
            ["nonce"] = pending.Nonce,
            ["code_challenge"] = BffRequest.Base64Url(BffRequest.Hash(pending.Verifier)),
            ["code_challenge_method"] = "S256",
        };
        if (reauthenticate == true)
        {
            query["prompt"] = "login"; // step-up: the sign-in session is not enough, the person must authenticate again
        }

        return Results.Redirect(QueryHelpers.AddQueryString(tenant.OriginText + "/connect/authorize", query));
    }

    private static async Task<IResult> CallbackAsync(HttpContext http, BffProfile profile, string? code, string? state)
    {
        var options = profile.Options(http.RequestServices);
        if (await TenantAsync(http, profile) is not { } tenant)
        {
            return Results.NotFound();
        }

        var organization = tenant.OrganizationId;
        http.Response.Headers.CacheControl = "no-store";
        var pending = http.Request.Cookies[profile.SignInCookie] is { } cookie && BffRequest.FromBase64Url(cookie) is { } bytes
            ? Seal.Open<PendingSignIn>(options.SessionKey, bytes, BffRequest.SignInContext(profile, organization))
            : null;
        http.Response.Cookies.Delete(profile.SignInCookie, BffRequest.Cookie(TimeSpan.Zero, SameSiteMode.Lax));
        if (pending is null || pending.ExpiresAt <= Now(http) || string.IsNullOrEmpty(code) || !BffRequest.Same(state, pending.State))
        {
            return Problem(Error.Validation("bff.sign_in_invalid", "The sign-in could not be completed. Start again."));
        }

        if (await ExchangeAsync(http, profile, options, tenant, code, pending) is not { } tokens)
        {
            return Problem(Error.Validation("bff.sign_in_failed", "The sign-in could not be completed. Start again."));
        }

        // A new session id at every sign-in (no fixation); the previous one, if any, ends now.
        await EndSessionAsync(http, profile, organization);
        var id = BffRequest.Random();
        var idHash = BffRequest.Hash(id);
        var session = new BffSession(tokens.AccessToken, tokens.IdToken, BffRequest.Random(), tokens.DisplayName);
        var now = Now(http);
        var lifetime = tokens.Lifetime < BffOptions.MaxSessionLifetime ? tokens.Lifetime : BffOptions.MaxSessionLifetime;
        await Store(http).AddAsync(profile.Name, organization, idHash, Seal.Protect(options.SessionKey, session, BffRequest.SessionContext(profile, organization, idHash)), now, now + lifetime, http.RequestAborted);
        http.Response.Cookies.Append(profile.SessionCookie, id, BffRequest.Cookie(lifetime, SameSiteMode.Strict));
        return Results.Redirect(pending.ReturnTo);
    }

    private sealed record Tokens(string AccessToken, string IdToken, TimeSpan Lifetime, string DisplayName);

    /// <summary>
    /// Exchanges the code at this installation's own token endpoint. The ID token comes straight from that endpoint over the back channel (OpenID Connect Core 3.1.3.7), so its claims are checked
    /// (audience, nonce, issuer) and its signature is not checked again here.
    /// </summary>
    private static async Task<Tokens?> ExchangeAsync(HttpContext http, BffProfile profile, BffOptions options, BffTenant tenant, string code, PendingSignIn pending)
    {
        if (await ClientAsync(http, profile, options, tenant) is not { Secret.Length: > 0 } credentials)
        {
            return Failed(http, profile, "the client secret is not available");
        }

        using var client = http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(BackchannelClient);
        try
        {
            var answer = await RedeemAsync(client, profile, options, tenant, credentials, code, pending, http.RequestAborted);

            // The secret may have been replaced since it was read (FR-APP-009). The server refused the client, so the code is unused: with a different secret, once more.
            if (await IsClientRefusedAsync(answer, http.RequestAborted))
            {
                ForgetClient(http, profile, tenant);
                if (await ClientAsync(http, profile, options, tenant) is { Secret.Length: > 0 } replaced && replaced != credentials)
                {
                    answer.Dispose();
                    credentials = replaced;
                    answer = await RedeemAsync(client, profile, options, tenant, credentials, code, pending, http.RequestAborted);
                }
            }

            using var response = answer;
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.BadRequest)
                {
                    ForgetClient(http, profile, tenant);
                }

                return Failed(http, profile, "the token endpoint answered " + (int)response.StatusCode);
            }

            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(http.RequestAborted));
            var access = body.RootElement.GetProperty("access_token").GetString();
            var idToken = body.RootElement.GetProperty("id_token").GetString();
            var seconds = body.RootElement.GetProperty("expires_in").GetInt32();
            if (string.IsNullOrEmpty(access) || idToken?.Split('.') is not { Length: 3 } parts || seconds <= 0 || BffRequest.FromBase64Url(parts[1]) is not { } claimBytes)
            {
                return Failed(http, profile, "the token response is incomplete");
            }

            using var claims = JsonDocument.Parse(claimBytes);
            var root = claims.RootElement;
            if (Text(root, "aud") != credentials.ClientId)
            {
                return Failed(http, profile, "the ID token is not for this client (aud)");
            }

            if (!BffRequest.Same(Text(root, "nonce"), pending.Nonce))
            {
                return Failed(http, profile, "the ID token is not for this sign-in (nonce)");
            }

            var expected = http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current!.Issuer.AbsoluteUri;
            if (!string.Equals(Text(root, "iss"), expected, StringComparison.Ordinal))
            {
                return Failed(http, profile, $"the ID token's issuer '{Text(root, "iss")}' is not this organization's issuer '{expected}'");
            }

            return new Tokens(access, idToken, TimeSpan.FromSeconds(seconds), Text(root, "name") ?? Text(root, "preferred_username") ?? Text(root, "sub") ?? string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return Failed(http, profile, ex.GetType().Name + (ex.InnerException is { } inner ? " (" + inner.GetType().Name + ": " + inner.Message + ")" : string.Empty));
        }
    }

    private static async Task<HttpResponseMessage> RedeemAsync(HttpClient client, BffProfile profile, BffOptions options, BffTenant tenant, BffClientCredentials credentials, string code, PendingSignIn pending, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Backchannel, "/connect/token"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = credentials.ClientId,
                ["client_secret"] = credentials.Secret,
                ["code"] = code,
                ["code_verifier"] = pending.Verifier,
                ["redirect_uri"] = tenant.RedirectUri(profile),
            }),
        };
        request.Headers.Host = tenant.Origin.Authority; // the organization and the issuer follow the host name the browser uses
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await client.SendAsync(request, cancellationToken);
    }

    private static async Task<bool> IsClientRefusedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is not (System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.BadRequest))
        {
            return false;
        }

        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            return body.RootElement.ValueKind == JsonValueKind.Object && Text(body.RootElement, "error") == "invalid_client";
        }
        catch (JsonException)
        {
            return false; // not an OAuth error: handled as any other refusal
        }
    }

    // For the operator. The reason never holds a code, a token or a response body.
    private static Tokens? Failed(HttpContext http, BffProfile profile, string reason)
    {
        var logger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(BffEndpoints));
        if (logger is not null)
        {
            LogExchangeFailed(logger, profile.Name, reason, null);
        }

        return null;
    }

    private static readonly Action<ILogger, string, string, Exception?> LogExchangeFailed =
        LoggerMessage.Define<string, string>(LogLevel.Warning, new EventId(60, "BffSignInFailed"), "{Profile} sign-in failed: {Reason}");

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<IResult> UserAsync(HttpContext http, BffProfile profile)
    {
        if (await TenantAsync(http, profile) is not { OrganizationId: var organization })
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "no-store";
        // The contract's `authenticated` is how the Console learns that it has to sign in, so no session is an ordinary answer, not an error.
        return await SessionAsync(http, profile, organization) is { } current
            ? Results.Json(new { authenticated = true, displayName = current.Session.DisplayName, organization = organization.ToString(), csrfToken = current.Session.CsrfToken })
            : Results.Json(new { authenticated = false });
    }

    /// <summary>A GET, as the contract says, so the antiforgery token cannot be required: only a request the browser marks as the Console's own may sign someone out.</summary>
    private static async Task<IResult> LogoutAsync(HttpContext http, BffProfile profile)
    {
        var options = profile.Options(http.RequestServices);
        if (await TenantAsync(http, profile) is not { } tenant)
        {
            return Results.NotFound();
        }

        var organization = tenant.OrganizationId;
        if (!BffRequest.FromOwnOrigin(http.Request, tenant))
        {
            return Problem(Error.Forbidden("csrf.invalid", "The request does not come from the " + profile.Name + "."));
        }

        var current = await SessionAsync(http, profile, organization);
        await EndSessionAsync(http, profile, organization);
        http.Response.Cookies.Delete(profile.SessionCookie, BffRequest.Cookie(TimeSpan.Zero, SameSiteMode.Strict));
        http.Response.Headers.CacheControl = "no-store";
        // The organization's end-session endpoint then ends the sign-in session itself.
        if (current is null || await ClientIdAsync(http, profile, options, tenant) is not { } clientId)
        {
            return Results.Redirect(profile.SignedOutPath);
        }

        return Results.Redirect(QueryHelpers.AddQueryString(tenant.OriginText + "/connect/logout", new Dictionary<string, string?> { ["client_id"] = clientId, ["id_token_hint"] = current.Value.Session.IdToken }));
    }

    private static async Task<(BffSession Session, byte[] IdHash)?> SessionAsync(HttpContext http, BffProfile profile, Guid organization)
    {
        if (http.Request.Cookies[profile.SessionCookie] is not { Length: > 0 and <= 128 } id)
        {
            return null;
        }

        var idHash = BffRequest.Hash(id);
        var payload = await Store(http).FindAsync(profile.Name, organization, idHash, Now(http), http.RequestAborted);
        var options = profile.Options(http.RequestServices);
        return payload is not null && Seal.Open<BffSession>(options.SessionKey, payload, BffRequest.SessionContext(profile, organization, idHash)) is { } session ? (session, idHash) : null;
    }

    private static async Task EndSessionAsync(HttpContext http, BffProfile profile, Guid organization)
    {
        if (http.Request.Cookies[profile.SessionCookie] is { Length: > 0 and <= 128 } id)
        {
            await Store(http).RemoveAsync(profile.Name, organization, BffRequest.Hash(id), http.RequestAborted);
        }
    }

    /// <summary>
    /// The organization this request's Console is for (AS-CON-09): the one the host resolved to (only an <c>Active</c> one gets this far). A tenant is served on its registered hostname only,
    /// over https. Null: no Console here. Everything comes from the resolved organization and configuration, never from request headers.
    /// </summary>
    internal static async Task<BffTenant?> TenantAsync(HttpContext http, BffProfile profile)
    {
        if (http.RequestServices.GetRequiredService<IOrganizationContextAccessor>().Current is not { } current
            || await http.RequestServices.GetRequiredService<IBffOrganization>().IdAsync(http.RequestAborted) is not { } platform)
        {
            return null;
        }

        var isPlatform = platform == current.OrganizationId.Value;
        if (isPlatform && !profile.ServesPlatform)
        {
            return null;
        }

        if (!isPlatform && !string.Equals(http.Request.Host.Host, current.Issuer.Host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return profile.Options(http.RequestServices).OriginFor(isPlatform, current.Issuer) is { } origin
            ? new BffTenant(current.OrganizationId.Value, isPlatform, origin)
            : null;
    }

    /// <summary>The client this profile signs in with for that organization: the Console's one configured client with its secret, or the organization's own portal client. Null when it cannot be read.</summary>
    private static async Task<BffClientCredentials?> ClientAsync(HttpContext http, BffProfile profile, BffOptions options, BffTenant tenant)
    {
        if (profile.ClientPerOrganization)
        {
            return await http.RequestServices.GetRequiredService<IAccountPortalClients>().GetAsync(tenant.OrganizationId, http.RequestAborted);
        }

        return await http.RequestServices.GetRequiredService<IBffClientSecret>().GetAsync(tenant, http.RequestAborted) is { Length: > 0 } secret
            ? new BffClientCredentials(options.ClientId, secret)
            : null;
    }

    /// <summary>Only the client's id, for the redirects: the Console's is configured and needs no vault; each organization's portal client is found in it.</summary>
    private static async Task<string?> ClientIdAsync(HttpContext http, BffProfile profile, BffOptions options, BffTenant tenant) =>
        profile.ClientPerOrganization ? (await ClientAsync(http, profile, options, tenant))?.ClientId : options.ClientId;

    private static void ForgetClient(HttpContext http, BffProfile profile, BffTenant tenant)
    {
        if (profile.ClientPerOrganization)
        {
            http.RequestServices.GetRequiredService<IAccountPortalClients>().Forget(tenant.OrganizationId);
        }
        else
        {
            http.RequestServices.GetRequiredService<IBffClientSecret>().Forget(tenant);
        }
    }

    private static IBffSessionStore Store(HttpContext http) => http.RequestServices.GetRequiredService<IBffSessionStore>();

    private static DateTimeOffset Now(HttpContext http) => (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

    private static IResult Unauthenticated() => Problem(Error.Unauthorized("auth.unauthenticated", "Sign in to continue."));

    private static IResult Problem(Error error) => ProblemResults.From(error);

    private static Task WriteAsync(HttpContext http, IResult result)
    {
        http.Response.Headers.CacheControl = "no-store";
        return result.ExecuteAsync(http);
    }
}
