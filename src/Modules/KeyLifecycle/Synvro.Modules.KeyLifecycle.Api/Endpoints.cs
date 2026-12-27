using Synvro.Modules.KeyLifecycle.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.KeyLifecycle.Application;

namespace Synvro.Modules.KeyLifecycle.Api;

/// <summary>Admin API of module 006 (<c>contracts/openapi.yaml</c>): key metadata and rotation. No private material and no vault reference ever leaves; the organization of the route must be the one of the request (404 otherwise).</summary>
public static class KeyEndpoints
{
    public static IEndpointRouteBuilder MapKeysApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}");

        g.MapGet("/keys", async (Guid organizationId, IOrganizationContextAccessor ctx, KeyQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            // The contract's page; an organization has few key versions, so there is only one.
            var result = await queries.ListAsync(ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(new ListPage<KeyVersionDto>(result.Value, null));
        }).Produces<ListPage<KeyVersionDto>>();

        g.MapPost("/keys:rotate", async (Guid organizationId, RotateRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new RotateKeysCommand(body?.Reason, body?.Purpose, body?.Algorithm), ct))).Produces<KeyVersionDto>();

        g.MapPost("/keys/{kid}:revoke", async (Guid organizationId, string kid, RevokeRequest? body, IOrganizationContextAccessor ctx, IPlatformCaller platform, ICommandBus bus, CancellationToken ct) =>
        {
            if (!NotOwn(ctx, organizationId))
            {
                // The Platform Organization's own keys: a request, then a second platform owner repeats the call with its approvalId (FR-KEY-004, AS-KEY-14, AS-KEY-15).
                if (await platform.IsPlatformCallerAsync(ct))
                {
                    if (body?.ApprovalId is { } approval)
                    {
                        return Map(await bus.SendAsync(new ApprovePlatformKeyRevocationCommand(kid, approval), ct));
                    }

                    var asked = await bus.SendAsync(new RequestPlatformKeyRevocationCommand(kid, body?.Reason, body?.SignOutEveryone ?? false), ct);
                    return asked.IsFailure ? ProblemResults.From(asked.Error) : Results.Json(asked.Value, statusCode: StatusCodes.Status202Accepted);
                }

                return Map(await bus.SendAsync(new RevokeKeyCommand(kid, body?.Reason, body?.SignOutEveryone ?? false), ct));
            }

            // Another organization: only a caller acting on the platform may name it (AS-KEY-12); anyone else is told it does not exist.
            return await platform.IsPlatformCallerAsync(ct)
                ? Map(await bus.SendAsync(new RevokeTenantKeyCommand(organizationId, kid, body?.Reason, body?.SignOutEveryone ?? false), ct))
                : NotFound();
        }).Produces<KeyVersionDto>().Produces<PlatformKeyApprovalDto>(StatusCodes.Status202Accepted);

        // The open requests to revoke a platform key (AS-KEY-20): only for the caller's own (the Platform) organization, otherwise the route does not exist.
        g.MapGet("/keys/revocation-requests", async (Guid organizationId, IOrganizationContextAccessor ctx, IPlatformCaller platform, PlatformKeyRequestQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId) || !await platform.IsPlatformCallerAsync(ct))
            {
                return NotFound();
            }

            var result = await queries.ListOpenAsync(ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(new ListPage<OpenPlatformKeyRequest>(result.Value, null));
        }).Produces<ListPage<OpenPlatformKeyRequest>>();

        // Withdraws an open request to revoke a key of the Platform Organization (AS-KEY-19); only for the caller's own (the Platform) organization, otherwise the route does not exist.
        g.MapDelete("/keys/{kid}/revocation-requests/{approvalId:guid}", async (Guid organizationId, string kid, Guid approvalId, IOrganizationContextAccessor ctx, IPlatformCaller platform, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId) || !await platform.IsPlatformCallerAsync(ct))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new CancelPlatformKeyRevocationCommand(kid, approvalId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        // The keys of another organization, for a platform owner (AS-KEY-21; owner decision 2026-12-06): a platform-level route beside the organization-scoped one, which is unchanged. Anyone not acting on the platform
        // is told the route does not exist (counted, not written to the platform's trail: a tenant could fill it); a platform caller without key.read_tenant is refused and audited by the pipeline.
        app.MapGet("/admin/v1/platform/organizations/{organizationId:guid}/keys", async (Guid organizationId, string? purpose, string? state, IPlatformCaller platform, ICommandBus bus, CancellationToken ct) =>
        {
            if (!await platform.IsPlatformCallerAsync(ct))
            {
                Refused.Add(1);
                return NotFound();
            }

            var result = await bus.SendAsync(new ListTenantKeysCommand(organizationId, purpose, state), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(new ListPage<TenantKeyVersionDto>(result.Value, null));
        }).Produces<ListPage<TenantKeyVersionDto>>();

        return app;
    }

    private static readonly System.Diagnostics.Metrics.Counter<long> Refused = new System.Diagnostics.Metrics.Meter("Synvro.Keys").CreateCounter<long>("synvro.keys.tenant_list.refused", description: "Calls of the tenant key list by someone not acting on the platform");

    private static IResult Map<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid routeId) => ctx.Current?.OrganizationId.Value != routeId;
}

/// <summary>Body of <c>revokeKey</c>. <c>approvalId</c> is for keys of the Platform Organization: without it a request is opened (202), with it a different platform owner approves.</summary>
public sealed record RevokeRequest(string? Reason, Guid? ApprovalId, bool? SignOutEveryone = null);

/// <summary>Body of <c>rotateKeys</c>. Only ES256 signing keys exist in this slice: any other purpose or algorithm is a 422.</summary>
public sealed record RotateRequest(string? Purpose, string? Algorithm, string? Reason);
