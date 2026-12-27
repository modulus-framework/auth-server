using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.UnitsGroups.Application;

namespace Synvro.Modules.UnitsGroups.Api;

/// <summary>
/// Admin API of module 005, units (<c>contracts/openapi.yaml</c>). Endpoints contain no logic: authorization, audit and the unit of work are in the command pipeline. The organization of
/// the route must be the one of the request context, otherwise 404 (AS-RLM-14); the organization is never taken from a body.
/// </summary>
public static class UnitsEndpoints
{
    public static IEndpointRouteBuilder MapUnitsApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/units");

        g.MapPost("/", async (Guid organizationId, UnitWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new CreateUnitCommand(body?.ParentId, body?.Name, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/units/{result.Value.Id}", result.Value);
        }).Produces<UnitDto>(StatusCodes.Status201Created);

        g.MapGet("/", async (Guid organizationId, int? limit, string? cursor, IOrganizationContextAccessor ctx, UnitQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListAsync(limit, cursor, ct))).Produces<UnitPage>();

        g.MapGet("/{unitId:guid}", async (Guid organizationId, Guid unitId, IOrganizationContextAccessor ctx, UnitQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : WithEtag(await queries.GetAsync(unitId, ct))).Produces<UnitDto>();

        // Optimistic concurrency: If-Match carries the ETag of the GET; missing is 422, stale is 409. A field that is absent stays; "parentId": null moves the unit to the top.
        g.MapPatch("/{unitId:guid}", async (Guid organizationId, Guid unitId, JsonElement? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (!TryRead(body, out var name, out var move, out var parent, out var disabled, out var invalid))
            {
                return ProblemResults.From(invalid!);
            }

            return WithEtag(await bus.SendAsync(new PatchUnitCommand(unitId, IfMatch(http), name, move, parent, disabled), ct));
        }).Produces<UnitDto>();

        // The strategy for the members is decided by the caller: "block" (the default) or "reassign" to another unit. Units below the unit are never deleted with it.
        g.MapDelete("/{unitId:guid}", async (Guid organizationId, Guid unitId, string? strategy, Guid? reassignTo, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DeleteUnitCommand(unitId, strategy, reassignTo), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        g.MapGet("/{unitId:guid}/members", async (Guid organizationId, Guid unitId, int? limit, string? cursor, IOrganizationContextAccessor ctx, UnitQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListMembersAsync(unitId, limit, cursor, ct))).Produces<UnitMemberPage>();

        // A new membership is 201 with its address; a role set on an existing one is 200.
        g.MapPost("/{unitId:guid}/members", async (Guid organizationId, Guid unitId, MemberWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body?.UserId is not { } userId)
            {
                return ProblemResults.From(Error.Validation("unit.member_invalid", "A userId and a role are required."));
            }

            var result = await bus.SendAsync(new AddUnitMemberCommand(unitId, userId, body.Role, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                : result.Value.Created ? Results.Created($"/admin/v1/organizations/{organizationId}/units/{unitId}/members?userId={userId}", result.Value) : Results.Ok(result.Value);
        }).Produces<UnitMemberDto>(StatusCodes.Status201Created).Produces<UnitMemberDto>();

        g.MapGet("/{unitId:guid}/policy", async (Guid organizationId, Guid unitId, IOrganizationContextAccessor ctx, UnitQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.GetPolicyAsync(unitId, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<UnitPolicyDto>();

        g.MapPut("/{unitId:guid}/policy", async (Guid organizationId, Guid unitId, UnitPolicyRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body is null)
            {
                return ProblemResults.From(Error.Validation("unit.policy_invalid", "A policy is required."));
            }

            var result = await bus.SendAsync(new SetUnitPolicyCommand(unitId, body.MfaRequired, body.SessionMaxMinutes, body.AllowedAuthMethods), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        }).Produces<UnitPolicyDto>();

        g.MapPost("/{unitId:guid}/invitations", async (Guid organizationId, Guid unitId, UnitInvitationRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new InviteToUnitCommand(unitId, body?.Email, body?.Role, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/units/{unitId}/invitations/{result.Value.Id}", result.Value);
        }).Produces<UnitInvitationDto>(StatusCodes.Status201Created);

        g.MapDelete("/{unitId:guid}/invitations/{invitationId:guid}", async (Guid organizationId, Guid unitId, Guid invitationId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new RevokeUnitInvitationCommand(unitId, invitationId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        g.MapDelete("/{unitId:guid}/members", async (Guid organizationId, Guid unitId, Guid? userId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (userId is not { } user)
            {
                return ProblemResults.From(Error.Validation("unit.member_invalid", "The userId query parameter is required."));
            }

            var result = await bus.SendAsync(new RemoveUnitMemberCommand(unitId, user), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        MapGroups(app);
        return app;
    }

    private static void MapGroups(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/groups");

        g.MapPost("/", async (Guid organizationId, GroupWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new CreateGroupCommand(body?.UnitId, body?.ParentId, body?.Name, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/groups/{result.Value.Id}", result.Value);
        }).Produces<GroupDto>(StatusCodes.Status201Created);

        g.MapGet("/", async (Guid organizationId, int? limit, string? cursor, IOrganizationContextAccessor ctx, GroupQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListAsync(limit, cursor, ct))).Produces<GroupPage>();

        g.MapGet("/{groupId:guid}", async (Guid organizationId, Guid groupId, IOrganizationContextAccessor ctx, GroupQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : WithEtag(await queries.GetAsync(groupId, ct))).Produces<GroupDto>();

        // Optimistic concurrency as for units: If-Match carries the ETag of the GET; missing is 422, stale 409. "parentId": null moves the group to the top.
        g.MapPatch("/{groupId:guid}", async (Guid organizationId, Guid groupId, JsonElement? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (!TryReadGroup(body, out var name, out var move, out var parent, out var invalid))
            {
                return ProblemResults.From(invalid!);
            }

            var result = await bus.SendAsync(new PatchGroupCommand(groupId, IfMatch(http), name, move, parent), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : new GroupEtagResult(result.Value);
        }).Produces<GroupDto>();

        g.MapDelete("/{groupId:guid}", async (Guid organizationId, Guid groupId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DeleteGroupCommand(groupId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        g.MapGet("/{groupId:guid}/role-assignments", async (Guid organizationId, Guid groupId, HttpResponse response, IOrganizationContextAccessor ctx, GroupQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.GetRolesAsync(groupId, ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            response.Headers.ETag = ContentVersion.Of(result.Value.Ids);
            return Results.Ok(result.Value);
        }).Produces<GroupRolesDto>();

        // Replaces the roles of the group; If-Match carries the ETag of the GET.
        g.MapPut("/{groupId:guid}/role-assignments", async (Guid organizationId, Guid groupId, GroupRolesRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body?.Ids is not { } ids)
            {
                return ProblemResults.From(Error.Validation("group.roles_invalid", "A JSON object with ids is required."));
            }

            var ifMatch = http.Headers.IfMatch.Count == 0 ? null : http.Headers.IfMatch.ToString();
            var result = await bus.SendAsync(new PutGroupRolesCommand(groupId, ids, ifMatch), ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            http.HttpContext.Response.Headers.ETag = ContentVersion.Of(result.Value.Ids);
            return Results.Ok(result.Value);
        }).Produces<GroupRolesDto>();

        g.MapGet("/{groupId:guid}/application-assignments", async (Guid organizationId, Guid groupId, HttpResponse response, IOrganizationContextAccessor ctx, GroupQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.GetApplicationsAsync(groupId, ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            response.Headers.ETag = result.Value.ETag;
            return Results.Ok(result.Value);
        }).Produces<GroupApplicationsDto>();

        // Replaces the applications of the group; If-Match, when sent, carries the ETag of the GET.
        g.MapPut("/{groupId:guid}/application-assignments", async (Guid organizationId, Guid groupId, GroupApplicationsRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body?.Ids is not { } ids)
            {
                return ProblemResults.From(Error.Validation("group.applications_invalid", "A JSON object with ids is required."));
            }

            var ifMatch = http.Headers.IfMatch.Count == 0 ? null : http.Headers.IfMatch.ToString();
            var result = await bus.SendAsync(new PutGroupApplicationsCommand(groupId, ids, ifMatch), ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            http.HttpContext.Response.Headers.ETag = result.Value.ETag;
            return Results.Ok(result.Value);
        }).Produces<GroupApplicationsDto>();

        g.MapGet("/{groupId:guid}/members", async (Guid organizationId, Guid groupId, int? limit, string? cursor, IOrganizationContextAccessor ctx, GroupQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListMembersAsync(groupId, limit, cursor, ct))).Produces<GroupMemberPage>();

        g.MapPost("/{groupId:guid}/members", async (Guid organizationId, Guid groupId, GroupMemberRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (body?.UserId is not { } userId)
            {
                return ProblemResults.From(Error.Validation("group.member_invalid", "A userId is required."));
            }

            var result = await bus.SendAsync(new AddGroupMemberCommand(groupId, userId, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure
                ? ProblemResults.From(result.Error)
                : result.Value.Created ? Results.Created($"/admin/v1/organizations/{organizationId}/groups/{groupId}/members?userId={userId}", result.Value) : Results.Ok(result.Value);
        }).Produces<GroupMemberDto>(StatusCodes.Status201Created).Produces<GroupMemberDto>();

        g.MapDelete("/{groupId:guid}/members", async (Guid organizationId, Guid groupId, Guid? userId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            if (userId is not { } user)
            {
                return ProblemResults.From(Error.Validation("group.member_invalid", "The userId query parameter is required."));
            }

            var result = await bus.SendAsync(new RemoveGroupMemberCommand(groupId, user), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }

    private static bool TryReadGroup(JsonElement? body, out string? name, out bool move, out Guid? parent, out Error? error)
    {
        name = null;
        move = false;
        parent = null;
        error = Error.Validation("group.patch_invalid", "A JSON object with name or parentId is required.");
        if (body is not { ValueKind: JsonValueKind.Object } o)
        {
            return false;
        }

        foreach (var property in o.EnumerateObject())
        {
            switch (property.Name)
            {
                case "name" when property.Value.ValueKind == JsonValueKind.String:
                    name = property.Value.GetString();
                    break;
                case "parentId" when property.Value.ValueKind == JsonValueKind.Null:
                    move = true;
                    break;
                case "parentId" when property.Value.ValueKind == JsonValueKind.String && property.Value.TryGetGuid(out var id):
                    move = true;
                    parent = id;
                    break;
                default:
                    error = Error.Validation("group.patch_invalid", $"The field '{property.Name}' is not valid here.");
                    return false;
            }
        }

        error = null;
        return true;
    }

    private sealed class GroupEtagResult(GroupDto body) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = $"\"{body.RowVersion.ToString(CultureInfo.InvariantCulture)}\"";
            await Results.Ok(body).ExecuteAsync(httpContext);
        }
    }

    private static IResult WithEtag(Result<GroupDto> result) => result.IsFailure ? ProblemResults.From(result.Error) : new GroupEtagResult(result.Value);

    private static bool TryRead(JsonElement? body, out string? name, out bool move, out Guid? parent, out bool? disabled, out Error? error)
    {
        name = null;
        move = false;
        parent = null;
        disabled = null;
        error = Error.Validation("unit.patch_invalid", "A JSON object with name, parentId or status is required.");
        if (body is not { ValueKind: JsonValueKind.Object } o)
        {
            return false;
        }

        foreach (var property in o.EnumerateObject())
        {
            switch (property.Name)
            {
                case "name" when property.Value.ValueKind == JsonValueKind.String:
                    name = property.Value.GetString();
                    break;
                case "parentId" when property.Value.ValueKind == JsonValueKind.Null:
                    move = true;
                    break;
                case "parentId" when property.Value.ValueKind == JsonValueKind.String && property.Value.TryGetGuid(out var id):
                    move = true;
                    parent = id;
                    break;
                case "status" when property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is "Active" or "Disabled":
                    disabled = property.Value.GetString() == "Disabled";
                    break;
                default:
                    error = Error.Validation("unit.patch_invalid", $"The field '{property.Name}' is not valid here.");
                    return false;
            }
        }

        error = null;
        return true;
    }

    private static IResult WithEtag(Result<UnitDto> result) => result.IsFailure ? ProblemResults.From(result.Error) : new EtagResult(result.Value);

    /// <summary>Parses <c>If-Match</c> (<c>"3"</c> or <c>W/"3"</c>); a missing or malformed value gives null, which the command refuses.</summary>
    private static int? IfMatch(HttpRequest http)
    {
        var raw = http.Headers.IfMatch.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        raw = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
        return int.TryParse(raw.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private sealed class EtagResult(UnitDto body) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = $"\"{body.RowVersion.ToString(CultureInfo.InvariantCulture)}\"";
            await Results.Ok(body).ExecuteAsync(httpContext);
        }
    }

    private static IResult Map<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid routeId) => ctx.Current?.OrganizationId.Value != routeId;
}

/// <summary>Body of <c>createUnit</c> (<c>UnitWrite</c>).</summary>
public sealed record UnitWriteRequest(string? Name, Guid? ParentId);

/// <summary>Body of <c>addUnitMember</c> (<c>Member</c>).</summary>
public sealed record MemberWriteRequest(Guid? UserId, string? Role);

/// <summary>Body of <c>createGroup</c> (<c>GroupWrite</c>).</summary>
public sealed record GroupWriteRequest(string? Name, Guid? UnitId, Guid? ParentId);

/// <summary>Body of <c>addGroupMember</c> (<c>GroupMember</c>).</summary>
public sealed record GroupMemberRequest(Guid? UserId);

public sealed record UnitPolicyRequest(bool? MfaRequired, int? SessionMaxMinutes, IReadOnlyList<string>? AllowedAuthMethods);

public sealed record UnitInvitationRequest(string? Email, string? Role);

public sealed record GroupApplicationsRequest(IReadOnlyList<Guid>? Ids);

public sealed record GroupRolesRequest(IReadOnlyList<string>? Ids);
