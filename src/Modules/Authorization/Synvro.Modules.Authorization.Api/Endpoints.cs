using Synvro.BuildingBlocks.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Modules.Authorization.Api;

/// <summary>Request body of <c>createRole</c>. The scope fields of the contract are not accepted yet: custom roles are organization-wide.</summary>
public sealed record RoleWriteRequest(string? Name, string? ParentRoleId, IReadOnlyList<string>? Permissions);

/// <summary>Body of <c>updateRole</c>. <c>ParentRoleId</c> is a <see cref="JsonElement"/> so that "absent" (unchanged) and an explicit <c>null</c> (remove the parent) differ.</summary>
public sealed record RolePatchRequest(string? Name, JsonElement ParentRoleId, IReadOnlyList<string>? Permissions);

/// <summary>One entry of <c>putRoleAssignments</c>: a role of one user or client at organization scope.</summary>
public sealed record RoleAssignmentRequest(string? SubjectType, Guid SubjectId, string? RoleId, string? ScopeType);

public sealed record RoleAssignmentsRequest(IReadOnlyList<RoleAssignmentRequest>? Assignments);

/// <summary>Admin API of module 013 (<c>contracts/openapi.yaml</c>), first part: roles and role assignments. A route organization other than the request's is 404 (AS-RLM-14).</summary>
public static class AuthorizationEndpoints
{
    public static IEndpointRouteBuilder MapAuthorizationApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        // The caller's own access in the organization of the request (host); no organization id in the route.
        app.MapGet("/admin/v1/me/capabilities", async (CapabilityQueries queries, CancellationToken ct) => WithContentEtag(await queries.GetAsync(ct))).Produces<CapabilitiesDto>();

        DecisionEndpoints.MapEvaluate(app);

        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}");
        PolicyEndpoints.Map(g);
        ApplicationPermissionEndpoints.Map(g);
        DecisionEndpoints.MapLog(g);

        g.MapGet("/roles", async (Guid organizationId, int? limit, string? cursor, IOrganizationContextAccessor ctx, RoleQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.ListAsync(limit, cursor, ct))).Produces<RolePage>();

        g.MapGet("/roles/{roleId}", async (Guid organizationId, string roleId, IOrganizationContextAccessor ctx, RoleQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : WithEtag(await queries.GetAsync(roleId, ct))).Produces<RoleDto>();

        g.MapPost("/roles", async (Guid organizationId, RoleWriteRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var key = http.Headers["Idempotency-Key"].ToString();
            var result = await bus.SendAsync(new CreateCustomRoleCommand(body?.Name, body?.ParentRoleId, body?.Permissions, string.IsNullOrEmpty(key) ? null : key), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/organizations/{organizationId}/roles/{result.Value.Id}", result.Value);
        }).Produces<RoleDto>(StatusCodes.Status201Created);

        // Merge semantics: absent fields stay; "parentRoleId": null removes the parent. If-Match carries the ETag of the GET: missing is 422, stale is 409. Built-in roles are immutable (409).
        g.MapPatch("/roles/{roleId}", async (Guid organizationId, string roleId, RolePatchRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, RoleQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var parentGiven = body is { ParentRoleId.ValueKind: not JsonValueKind.Undefined };
            string? parent = body is { ParentRoleId.ValueKind: JsonValueKind.String } ? body.ParentRoleId.GetString() : null;
            if (parentGiven && body!.ParentRoleId.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                return ProblemResults.From(Error.Validation("role.parent_not_found", "The parent must be a role id or null."));
            }

            var result = await bus.SendAsync(new UpdateCustomRoleCommand(roleId, body?.Name, body?.Permissions, IfMatch(http), parentGiven, parent), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : WithEtag(await queries.GetAsync(roleId, ct));
        }).Produces<RoleDto>();

        g.MapDelete("/roles/{roleId}", async (Guid organizationId, string roleId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new DeleteCustomRoleCommand(roleId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        g.MapGet("/role-assignments", async (Guid organizationId, string? subjectType, string? subjectId, HttpResponse response, IOrganizationContextAccessor ctx, RoleQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.AssignmentsOfAsync(subjectType, subjectId, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Assignments(response, result.Value);
        }).Produces<RoleAssignmentList>();

        g.MapPut("/role-assignments", async (Guid organizationId, string? subjectType, Guid? subjectId, RoleAssignmentsRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var entries = body?.Assignments;
            // An empty set removes every role; the subject is then named in the address, as in the read.
            if (entries is { Count: 0 } && subjectId is { } named)
            {
                var cleared = await bus.SendAsync(new ReplaceRoleAssignmentsCommand(subjectType ?? "user", named, [], http.Headers.IfMatch.FirstOrDefault()), ct);
                return cleared.IsFailure ? ProblemResults.From(cleared.Error) : Assignments(http.HttpContext.Response, cleared.Value);
            }

            if (entries is not { Count: > 0 } || entries.Any(e => e.SubjectId == Guid.Empty || string.IsNullOrWhiteSpace(e.RoleId)
                    || (e.SubjectType is not (null or "user" or "client")) || (e.ScopeType is not null && e.ScopeType != "organization"))
                || entries.Select(e => (e.SubjectType ?? "user", e.SubjectId)).Distinct().Count() != 1)
            {
                return ProblemResults.From(Error.Validation("role.assignment_invalid", "Give the roles of one user or client, at organization scope."));
            }

            var result = await bus.SendAsync(new ReplaceRoleAssignmentsCommand(entries[0].SubjectType ?? "user", entries[0].SubjectId, [.. entries.Select(e => e.RoleId!)], http.Headers.IfMatch.FirstOrDefault()), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Assignments(http.HttpContext.Response, result.Value);
        }).Produces<RoleAssignmentList>();

        return app;
    }

    private static IResult Assignments(HttpResponse response, IReadOnlyList<RoleAssignmentDto> assignments)
    {
        response.Headers.ETag = ContentVersion.Of(assignments.Select(a => a.RoleRef));
        return Results.Ok(new RoleAssignmentList(assignments));
    }

    private static IResult Map<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    /// <summary>The ETag of a custom role is its row version; built-in roles are immutable and have none.</summary>
    private static IResult WithEtag(Result<RoleDto> result)
    {
        if (result.IsFailure)
        {
            return ProblemResults.From(result.Error);
        }

        var role = result.Value;
        return role.RowVersion == 0 ? Results.Ok(role) : new EtagResult(role, role.RowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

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

    private sealed class EtagResult(object body, string tag) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = $"\"{tag}\"";
            await Results.Ok(body).ExecuteAsync(httpContext);
        }
    }

    /// <summary>The ETag of the capabilities is a hash of their content, so it changes exactly when the caller's access does.</summary>
    private static IResult WithContentEtag(Result<CapabilitiesDto> result)
    {
        if (result.IsFailure)
        {
            return ProblemResults.From(result.Error);
        }

        var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result.Value))))[..32].ToLowerInvariant();
        return new EtagResult(result.Value, tag);
    }

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid routeId) => ctx.Current?.OrganizationId.Value != routeId;
}

public sealed record RoleAssignmentList(IReadOnlyList<RoleAssignmentDto> Assignments);
