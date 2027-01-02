using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;

namespace Synvro.Modules.Applications.Api;

/// <summary>
/// Admin API of module 008 (<c>contracts/openapi.yaml</c>). Endpoints contain no logic: authorization, step-up, idempotency, audit and the unit of work are in the command pipeline.
/// The organization of the route must be the one of the request context, otherwise 404 (AS-RLM-14); the organization is never taken from a body.
/// </summary>
public static class ApplicationEndpoints
{
    /// <summary>Overlap of the old secret when a rotation does not say (24 hours, state-machines.md).</summary>
    public const int DefaultOverlapHours = 24;

    public static IEndpointRouteBuilder MapApplicationsApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        // FR-APP-009: a platform action on another organization, so the route's organization is not the caller's own. The command checks the platform-owner role itself.
        app.MapPost("/admin/v1/organizations/{organizationId:guid}/system-clients/{client}:rotate-secret", async (Guid organizationId, string client, SystemClientSecretRequest? body, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new RotateSystemClientSecretCommand(organizationId, client, body?.OverlapHours ?? DefaultOverlapHours), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<SystemClientSecretRotatedDto>();

        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/applications");

        g.MapPost("/", async (Guid organizationId, ApplicationCreateRequest body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(
                new CreateApplicationCommand(body?.Name, body?.Type, body?.RedirectUris, body?.Scopes, body?.GrantTypes, GenerateSecret: null, http.Headers["Idempotency-Key"].FirstOrDefault(), body?.FirstParty ?? false, body?.PostLogoutUris, body?.ConsentMode, body?.ClientId, body?.AllowedOrigins, body?.RequirePkce, body?.IdTokenSigningAlg),
                ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                : Results.Created($"/admin/v1/organizations/{organizationId}/applications/{result.Value.Application.Id}", result.Value);
        }).Produces<CreatedApplicationDto>(StatusCodes.Status201Created);

        g.MapGet("/", async (Guid organizationId, int? limit, string? cursor, IOrganizationContextAccessor ctx, ApplicationQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListAsync(limit, cursor, ct))).Produces<ApplicationPage>();

        g.MapGet("/{appId:guid}", async (Guid organizationId, Guid appId, IOrganizationContextAccessor ctx, ApplicationQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : WithEtag(await queries.GetAsync(appId, ct))).Produces<ApplicationDto>();

        g.MapPost("/{appId:guid}:activate", async (Guid organizationId, Guid appId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new SetApplicationStatusCommand(appId, Active: true), ct))).Produces<ApplicationDto>();

        g.MapPost("/{appId:guid}:deactivate", async (Guid organizationId, Guid appId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new SetApplicationStatusCommand(appId, Active: false), ct))).Produces<ApplicationDto>();

        g.MapDelete("/{appId:guid}", async (Guid organizationId, Guid appId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DeleteApplicationCommand(appId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        // Optimistic concurrency: If-Match carries the ETag (row version) of the GET; missing is 422, stale is 409.
        g.MapPatch("/{appId:guid}", async (Guid organizationId, Guid appId, ApplicationPatchRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : WithEtag(await bus.SendAsync(new PatchApplicationCommand(appId, body?.Name, body?.GrantTypes, body?.Scopes, body?.FirstParty, IfMatch(http), body?.ConsentMode, body?.RequirePkce, body?.IdTokenSigningAlg), ct))).Produces<ApplicationDto>();

        g.MapPut("/{appId:guid}/redirect-uris", async (Guid organizationId, Guid appId, UriListRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new ReplaceApplicationUrisCommand(appId, PostLogout: false, body?.Values), ct))).Produces<UriListDto>();

        g.MapPut("/{appId:guid}/post-logout-uris", async (Guid organizationId, Guid appId, UriListRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new ReplaceApplicationUrisCommand(appId, PostLogout: true, body?.Values), ct))).Produces<UriListDto>();

        g.MapPut("/{appId:guid}/origins", async (Guid organizationId, Guid appId, UriListRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new ReplaceApplicationOriginsCommand(appId, body?.Values), ct))).Produces<UriListDto>();

        g.MapPut("/{appId:guid}/backchannel-logout", async (Guid organizationId, Guid appId, BackchannelLogoutRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new SetBackchannelLogoutCommand(appId, body?.Uri, body?.SessionRequired ?? false), ct))).Produces<BackchannelLogoutDto>();

        g.MapPut("/{appId:guid}/assignment-policy", async (Guid organizationId, Guid appId, AssignmentPolicyRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : body?.Required is not { } required ? Map(Result.Failure<AssignmentPolicyDto>(Error.Validation("application.assignment_policy_invalid", "A JSON object with required is required."))) : Map(await bus.SendAsync(new SetApplicationAssignmentPolicyCommand(appId, required), ct))).Produces<AssignmentPolicyDto>();

        g.MapPut("/{appId:guid}/token-policy", async (Guid organizationId, Guid appId, TokenLifetimesDto? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : body is null ? Map(Result.Failure<TokenLifetimesDto>(Error.Validation("application.token_lifetime_invalid", "A body is required; an empty object restores the organization's lifetimes."))) : Map(await bus.SendAsync(new SetApplicationTokenPolicyCommand(appId, body), ct))).Produces<TokenLifetimesDto>();

        // The address the client publishes its keys at (FR-APP-002, AS-APP-04); null removes it.
        g.MapPut("/{appId:guid}/jwks-uri", async (Guid organizationId, Guid appId, ClientJwksUriDto? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : body is null ? Map(Result.Failure<ClientJwksUriDto>(Error.Validation("application.jwks_uri_invalid", "A body with jwksUri (a URL or null) is required."))) : Map(await bus.SendAsync(new SetClientJwksUriCommand(appId, body.JwksUri), ct))).Produces<ClientJwksUriDto>();

        g.MapPut("/{appId:guid}/mfa-policy", async (Guid organizationId, Guid appId, MfaPolicyRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : body is null ? Map(Result.Failure<MfaPolicyDto>(Error.Validation("application.mfa_policy_invalid", "A body with a boolean 'required' is required."))) : Map(await bus.SendAsync(new SetApplicationMfaPolicyCommand(appId, body.Required), ct))).Produces<MfaPolicyDto>();

        // A new secret; the previous one keeps working for the overlap (0 = it stops at once). The secret is in this response only (AS-APP-02).
        g.MapPost("/{appId:guid}/credentials", async (Guid organizationId, Guid appId, CredentialCreateRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new RotateClientSecretCommand(appId, body?.OverlapHours ?? DefaultOverlapHours, IdempotencyKey: http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                : Results.Created($"/admin/v1/organizations/{organizationId}/applications/{appId}", new CredentialDto(result.Value.CredentialId, "secret", "Active", result.Value.PreviousExpiresAt, result.Value.ClientSecret is { Length: > 0 } secret ? secret : null));
        }).Produces<CredentialDto>(StatusCodes.Status201Created);

        // Rotates one named credential: a new secret is issued and only the named one ends (after the overlap, 0 = at once). The secret is in this response only.
        g.MapPost("/{appId:guid}/credentials/{credentialId:guid}:rotate", async (Guid organizationId, Guid appId, Guid credentialId, CredentialCreateRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new RotateClientSecretCommand(appId, body?.OverlapHours ?? DefaultOverlapHours, credentialId), ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                : Results.Ok(new CredentialDto(result.Value.CredentialId, "secret", "Active", result.Value.PreviousExpiresAt, result.Value.ClientSecret));
        }).Produces<CredentialDto>();

        // A public key for private_key_jwt (FR-APP-002). Nothing secret is sent or returned; it is ended with the credential revoke route.
        g.MapPost("/{appId:guid}/keys", async (Guid organizationId, Guid appId, ClientKeyRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new RegisterClientKeyCommand(appId, body?.Jwk?.GetRawText()), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/applications/{appId}/credentials", result.Value);
        }).Produces<CredentialInfoDto>(StatusCodes.Status201Created);

        g.MapGet("/{appId:guid}/credentials", async (Guid organizationId, Guid appId, IOrganizationContextAccessor ctx, ApplicationQueries queries, IClock clock, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListCredentialsAsync(appId, clock.UtcNow, ct))).Produces<IReadOnlyList<CredentialInfoDto>>();

        // Ends one secret at once. Tokens already issued are not touched.
        g.MapPost("/{appId:guid}/credentials/{credentialId:guid}:revoke", async (Guid organizationId, Guid appId, Guid credentialId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new RevokeCredentialCommand(appId, credentialId), ct);
            return Map(result);
        }).Produces<CredentialInfoDto>();

        MapResources(app);
        MapScopes(app);
        return app;
    }

    /// <summary>Registered scopes (FR-APP-005). The update needs <c>If-Match</c> (422 without, 412 stale); the name cannot change.</summary>
    private static void MapScopes(IEndpointRouteBuilder app)
    {
        var s = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/scopes");

        s.MapPost("/", async (Guid organizationId, ScopeWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new CreateScopeCommand(body?.Name, body?.DisplayName, body?.Description, http.Headers["Idempotency-Key"].FirstOrDefault()) { ConsentRequired = body?.ConsentRequired ?? false, Claims = body?.Claims, RequiredPermissions = body?.RequiredPermissions }, ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                // A replayed answer does not keep the version; it is that of a new scope, 1.
                : new EtagResult<ScopeDto>(result.Value, Math.Max(result.Value.RowVersion, 1), $"/admin/v1/organizations/{organizationId}/scopes/{Uri.EscapeDataString(result.Value.Name)}");
        }).Produces<ScopeDto>(StatusCodes.Status201Created);

        s.MapGet("/", async (Guid organizationId, int? limit, string? cursor, IOrganizationContextAccessor ctx, ScopeQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListAsync(limit, cursor, ct))).Produces<ScopePage>();

        s.MapGet("/{name}", async (Guid organizationId, string name, IOrganizationContextAccessor ctx, ScopeQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : ScopeWithEtag(await queries.GetAsync(name, ct))).Produces<ScopeDto>();

        s.MapPatch("/{name}", async (Guid organizationId, string name, ScopeWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId)
                ? NotFound()
                : ScopeWithEtag(await bus.SendAsync(new UpdateScopeCommand(name, body?.Name, body?.DisplayName, body?.Description, IfMatch(http)) { ConsentRequired = body?.ConsentRequired, Claims = body?.Claims, RequiredPermissions = body?.RequiredPermissions }, ct))).Produces<ScopeDto>();

        s.MapDelete("/{name}", async (Guid organizationId, string name, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DeleteScopeCommand(name), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }

    /// <summary>Resources (audiences), FR-APP-005, contract draft.6. The write is a whole new resource; the update needs <c>If-Match</c> (422 without, 412 stale).</summary>
    private static void MapResources(IEndpointRouteBuilder app)
    {
        var r = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/resources");

        r.MapPost("/", async (Guid organizationId, ResourceWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new CreateResourceCommand(body?.Identifier, body?.Name, body?.Scopes, body?.Sensitive, body?.IntrospectionClientId, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                // A replayed answer does not keep the version; it is that of a new resource, 1.
                : new EtagResult<ResourceDto>(result.Value, Math.Max(result.Value.RowVersion, 1), $"/admin/v1/organizations/{organizationId}/resources/{result.Value.Id}");
        }).Produces<ResourceDto>(StatusCodes.Status201Created);

        r.MapGet("/", async (Guid organizationId, int? limit, string? cursor, IOrganizationContextAccessor ctx, ResourceQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListAsync(limit, cursor, ct))).Produces<ResourcePage>();

        r.MapGet("/{resourceId:guid}", async (Guid organizationId, Guid resourceId, IOrganizationContextAccessor ctx, ResourceQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : ResourceWithEtag(await queries.GetAsync(resourceId, ct))).Produces<ResourceDto>();

        r.MapPatch("/{resourceId:guid}", async (Guid organizationId, Guid resourceId, ResourceWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId)
                ? NotFound()
                : ResourceWithEtag(await bus.SendAsync(new UpdateResourceCommand(resourceId, body?.Identifier, body?.Name, body?.Scopes, body?.Sensitive, body?.IntrospectionClientId, IfMatch(http)), ct))).Produces<ResourceDto>();

        r.MapDelete("/{resourceId:guid}", async (Guid organizationId, Guid resourceId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DeleteResourceCommand(resourceId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }

    private static IResult ScopeWithEtag(Result<ScopeDto> result) => result.IsFailure ? ProblemResults.From(result.Error) : new EtagResult<ScopeDto>(result.Value, result.Value.RowVersion);

    private static IResult ResourceWithEtag(Result<ResourceDto> result) => result.IsFailure ? ProblemResults.From(result.Error) : new EtagResult<ResourceDto>(result.Value, result.Value.RowVersion);

    private sealed class EtagResult<T>(T body, int version, string? location = null) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = $"\"{version.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"";
            await (location is null ? Results.Ok(body) : Results.Created(location, body)).ExecuteAsync(httpContext);
        }
    }

    private static IResult WithEtag(Result<ApplicationDto> result) => result.IsFailure ? ProblemResults.From(result.Error) : new EtagResult(result.Value);

    /// <summary>Parses <c>If-Match</c> (<c>"3"</c> or <c>W/"3"</c>); a missing or malformed value gives null, which the command refuses.</summary>
    private static int? IfMatch(HttpRequest http)
    {
        var raw = http.Headers.IfMatch.FirstOrDefault()?.Trim();
        if (raw is null)
        {
            return null;
        }

        raw = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
        return int.TryParse(raw.Trim('"'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private sealed class EtagResult(ApplicationDto body) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = $"\"{body.RowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"";
            await Results.Ok(body).ExecuteAsync(httpContext);
        }
    }

    private static IResult Map<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid routeId) => ctx.Current?.OrganizationId.Value != routeId;
}

/// <summary>Body of <c>putRedirectUris</c> and <c>putPostLogoutUris</c> (<c>UriList</c>).</summary>
public sealed record UriListRequest(IReadOnlyList<string>? Values);

/// <summary>Body of <c>putBackchannelLogout</c>; a null or absent <c>uri</c> clears the registration.</summary>
/// <summary>Body of <c>putMfaPolicy</c>.</summary>
public sealed record MfaPolicyRequest(bool Required);

/// <summary>Body of <c>putAssignmentPolicy</c>.</summary>
public sealed record AssignmentPolicyRequest(bool? Required);

public sealed record BackchannelLogoutRequest(string? Uri, bool? SessionRequired);

public sealed record ApplicationCreateRequest(string? Name, string? Type, bool? FirstParty, IReadOnlyList<string>? GrantTypes, IReadOnlyList<string>? Scopes, IReadOnlyList<string>? RedirectUris, IReadOnlyList<string>? PostLogoutUris, string? ConsentMode = null, string? ClientId = null, IReadOnlyList<string>? AllowedOrigins = null, bool? RequirePkce = null, string? IdTokenSigningAlg = null);

public sealed record ApplicationPatchRequest(string? Name, IReadOnlyList<string>? GrantTypes, IReadOnlyList<string>? Scopes, bool? FirstParty, string? ConsentMode = null, bool? RequirePkce = null, string? IdTokenSigningAlg = null);

public sealed record CredentialCreateRequest(int? OverlapHours);

/// <summary>Body of <c>registerClientKey</c>: one public JSON Web Key.</summary>
public sealed record ClientKeyRequest(System.Text.Json.JsonElement? Jwk);

/// <summary><c>ExpiresAt</c> is when the previous secret stops working (null when it stopped at once).</summary>
public sealed record CredentialDto(Guid Id, string Kind, string State, DateTimeOffset? ExpiresAt, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Secret);

public sealed record SystemClientSecretRequest(int? OverlapHours);

/// <summary>Body of <c>createScope</c> and <c>updateScope</c> (<c>ScopeWrite</c>).</summary>
public sealed record ScopeWriteRequest(string? Name, string? DisplayName, string? Description, bool? ConsentRequired = null, IReadOnlyList<ScopeClaimDto>? Claims = null, IReadOnlyList<string>? RequiredPermissions = null);

/// <summary>Body of <c>createResource</c> and <c>updateResource</c> (<c>ResourceWrite</c>).</summary>
public sealed record ResourceWriteRequest(string? Identifier, string? Name, IReadOnlyList<string>? Scopes, bool? Sensitive, string? IntrospectionClientId);
