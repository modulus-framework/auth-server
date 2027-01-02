using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Api;

/// <summary>
/// Admin API of module 011 (<c>contracts/openapi.yaml</c>): a user's sessions. Endpoints contain no logic; a route organization other than the one of the request context is 404
/// (AS-RLM-14).
/// </summary>
/// <summary>Body of <c>signOutOrganization</c>: the reason, 1 to 500 characters.</summary>
public sealed record SignOutRequest(string? Reason);

/// <summary>Body of <c>putDevicePolicy</c>.</summary>
public sealed record DevicePolicyRequest(string? Mode, string? ApprovalMode, int? MaxDevicesPerUser, string? Reason);

public static class SessionEndpoints
{
    public static IEndpointRouteBuilder MapSessionsApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/users/{userId:guid}");

        g.MapGet("/sessions", async (Guid organizationId, Guid userId, int? limit, string? cursor, IOrganizationContextAccessor ctx, UserSessionQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NoOrganization();
            }

            Guid? before = null;
            if (!string.IsNullOrEmpty(cursor))
            {
                if (!Guid.TryParseExact(cursor, "N", out var decoded))
                {
                    return ProblemResults.From(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
                }

                before = decoded;
            }

            var result = await queries.ListAsync(userId, before, limit, ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                : Results.Ok(new ListPage<UserSessionItem>(
                    [.. result.Value.Items.Select(s => new UserSessionItem(s.Id, s.CreatedAt, s.LastSeenAt, s.IdleExpiresAt, s.AbsoluteExpiresAt, "Active", Current: false, s.Unusual))],
                    result.Value.Next?.ToString("N")));
        }).Produces<ListPage<UserSessionItem>>();

        g.MapDelete("/sessions/{sessionId}", async (Guid organizationId, Guid userId, string sessionId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NoOrganization();
            }

            if (!Guid.TryParse(sessionId, out var id))
            {
                return ProblemResults.From(Error.NotFound("session.not_found", "No such session."));
            }

            var result = await bus.SendAsync(new RevokeUserSessionCommand(userId, id), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        g.MapPost("/sessions:revoke-all", async (Guid organizationId, Guid userId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NoOrganization();
            }

            var result = await bus.SendAsync(new RevokeAllUserSessionsCommand(userId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        g.MapGet("/devices", async (Guid organizationId, Guid userId, IOrganizationContextAccessor ctx, DeviceQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NoOrganization();
            }

            var result = await queries.ListAsync(userId, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(new ListPage<DeviceDto>(result.Value, null));
        }).Produces<ListPage<DeviceDto>>();

        // The colon is part of the name, not a route parameter.
        foreach (var (verb, decision) in new[]
        {
            ("approve", DeviceDecision.Approve), ("reject", DeviceDecision.Reject), ("suspend", DeviceDecision.Suspend),
            ("reinstate", DeviceDecision.Reinstate), ("revoke", DeviceDecision.Revoke),
        })
        {
            g.MapPost("/devices/{deviceId:guid}:" + verb, async (Guid organizationId, Guid userId, Guid deviceId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            {
                if (NotOwn(ctx, organizationId))
                {
                    return NoOrganization();
                }

                var result = decision == DeviceDecision.Reject
                    ? await bus.SendAsync(new RejectDeviceCommand(userId, deviceId), ct)
                    : await bus.SendAsync(new DecideDeviceCommand(userId, deviceId, decision), ct);
                return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value.Device);
            }).Produces<DeviceDto>();
        }

        // FR-SES-009: shown once. The Location is the person's device list, as no code is a resource of its own.
        g.MapPost("/device-enrollment-codes", async (Guid organizationId, Guid userId, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NoOrganization();
            }

            var result = await bus.SendAsync(new IssueEnrollmentCodeCommand(userId, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                : Results.Created($"/admin/v1/organizations/{organizationId}/users/{userId}/devices", result.Value);
        }).Produces<EnrollmentCodeDto>(StatusCodes.Status201Created);

        // FR-SES-011: who has no approved device yet.
        app.MapGet("/admin/v1/organizations/{organizationId:guid}/reports/device-readiness", async (Guid organizationId, IOrganizationContextAccessor ctx, DeviceReadinessQuery query, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NoOrganization();
            }

            var result = await query.RunAsync(ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<DeviceReadinessReport>();

        // FR-SES-015: platform commands, so the organization of the route is the target and not the caller's own.
        const string Resets = "/admin/v1/organizations/{organizationId:guid}/device-policy-resets";
        app.MapGet(Resets, async (Guid organizationId, DevicePolicyResetQueries queries, CancellationToken ct) =>
        {
            var result = await queries.ListAsync(organizationId, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(new ItemList<DevicePolicyResetDto>(result.Value));
        }).Produces<ItemList<DevicePolicyResetDto>>();

        app.MapPost(Resets, async (Guid organizationId, DevicePolicyResetBody body, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new RequestDevicePolicyResetCommand(organizationId, body.Reason, body.TicketReference), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/device-policy-resets", result.Value);
        }).Produces<DevicePolicyResetDto>(StatusCodes.Status201Created);

        app.MapPost(Resets + "/{resetId:guid}:approve", async (Guid organizationId, Guid resetId, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new ApproveDevicePolicyResetCommand(organizationId, resetId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<DevicePolicyResetDto>();

        app.MapGet("/admin/v1/organizations/{organizationId:guid}/device-policy", async (Guid organizationId, IOrganizationContextAccessor ctx, DevicePolicyQueries queries, HttpContext http, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NoOrganization();
            }

            var result = await queries.GetAsync(ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Tagged(http, result.Value);
        }).Produces<DevicePolicyDto>();

        app.MapPut("/admin/v1/organizations/{organizationId:guid}/device-policy", async (
            Guid organizationId, DevicePolicyRequest request, IOrganizationContextAccessor ctx, ICommandBus bus, HttpContext http, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NoOrganization();
            }

            var tag = http.Request.Headers.IfMatch.FirstOrDefault()?.Trim().Trim('"');
            int? version = int.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
            var result = await bus.SendAsync(new ReplaceDevicePolicyCommand(request.Mode, request.ApprovalMode, request.MaxDevicesPerUser, request.Reason, version), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Tagged(http, result.Value);
        }).Produces<DevicePolicyDto>();

        app.MapPost("/admin/v1/organizations/{organizationId:guid}/sessions:revoke-all", async (Guid organizationId, SignOutRequest? body, IOrganizationContextAccessor ctx, IPlatformCaller platform, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                // Another organization: only a caller acting on the platform may name it (FR-SES-013, AS-SES-27); anyone else is told it does not exist.
                if (!await platform.IsPlatformCallerAsync(ct))
                {
                    return NoOrganization();
                }

                var tenant = await bus.SendAsync(new SignOutTenantCommand(organizationId, body?.Reason), ct);
                return tenant.IsFailure ? ProblemResults.From(tenant.Error) : Results.Ok(new SignOutCounts(tenant.Value.Sessions, tenant.Value.TokenFamilies));
            }

            var result = await bus.SendAsync(new SignOutOrganizationCommand(body?.Reason), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(new SignOutCounts(result.Value.Sessions, result.Value.TokenFamilies));
        }).Produces<SignOutCounts>();

        return app;
    }

    private static IResult NoOrganization() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static IResult Tagged(HttpContext http, DevicePolicyDto policy)
    {
        http.Response.Headers.ETag = $"\"{policy.Version.ToString(CultureInfo.InvariantCulture)}\"";
        return Results.Ok(policy);
    }

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid routeId) => ctx.Current?.OrganizationId.Value != routeId;
}

public sealed record DevicePolicyResetBody(string? Reason, string? TicketReference);

/// <summary>A live session of a user as an administrator sees it.</summary>
public sealed record UserSessionItem(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, DateTimeOffset IdleExpiresAt, DateTimeOffset AbsoluteExpiresAt, string Status, bool Current, bool Unusual = false);

public sealed record SignOutCounts(int Sessions, int TokenFamilies);
