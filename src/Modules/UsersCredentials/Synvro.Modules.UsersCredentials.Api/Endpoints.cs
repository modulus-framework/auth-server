using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Api;

/// <summary>Request body of <c>createUser</c>. <c>SendInvitation: true</c> is refused (422) until the invitation lifecycle and the notification module exist; it is never accepted silently.</summary>
/// <summary>Request body of <c>updateUser</c>; see <see cref="PatchUserCommand"/> for the merge rules. Email and phone are detected only to be refused.</summary>
public sealed record UserPatchRequest(string? DisplayName, string? Locale, string? Timezone, IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Attributes, string? Email, string? Phone);

/// <summary>Stands for the body of an operation that has none.</summary>
public sealed record NoBody;

/// <summary>Body of the lifecycle transitions (<c>Reason</c> in the contract): required, 1 to 500 characters.</summary>
public sealed record ReasonRequest(string? Reason);

public sealed record UserCreateRequest(string? Username, string? Email, string? DisplayName, string? InitialPassword, string? Locale, IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Attributes, bool? SendInvitation);

/// <summary>
/// Admin API of module 004 (<c>contracts/openapi.yaml</c>), users: create, read, patch, the lifecycle transitions and requiring a password change. Endpoints contain no logic; a route organization other than the one of the
/// request context is 404 (AS-RLM-14).
/// </summary>
public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUsersApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var g = app.MapGroup("/admin/v1/organizations/{organizationId:guid}/users");

        g.MapGet("/", async (Guid organizationId, int? limit, string? cursor, string? q, string? status, string? email, IOrganizationContextAccessor ctx, UserQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var search = UserSearch.From(q, status, email);
            return search.IsFailure ? ProblemResults.From(search.Error) : Map(await queries.ListAsync(limit, cursor, search.Value, ct));
        }).Produces<UserPage>();

        g.MapGet("/{userId:guid}", async (Guid organizationId, Guid userId, IOrganizationContextAccessor ctx, UserQueries queries, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await queries.GetAsync(userId, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : new EtagResult(result.Value);
        }).Produces<UserDto>();

        g.MapPost("/", async (Guid organizationId, UserCreateRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var key = http.Headers["Idempotency-Key"].ToString();
            var result = await bus.SendAsync(new CreateUserCommand(body?.Username, body?.Email, body?.DisplayName, body?.InitialPassword, string.IsNullOrEmpty(key) ? null : key, body?.Locale, body?.Attributes), ct);
            if (result.IsFailure)
            {
                return ProblemResults.From(result.Error);
            }

            var location = $"/admin/v1/organizations/{organizationId}/users/{result.Value.Id}";
            if (body?.SendInvitation != true)
            {
                return Results.Created(location, result.Value);
            }

            // The user exists now whatever happens next: the invitation is a second, separate command (its own permission, `user.invite`), so a failure to issue or to queue it
            // never undoes the creation. The body says what happened, and the invitation resource can be used to try again. Queued is not delivered.
            var invitation = await bus.SendAsync(new SendInvitationCommand(result.Value.Id, string.IsNullOrEmpty(key) ? null : key + ":invite"), ct);
            var created = System.Text.Json.JsonSerializer.SerializeToNode(result.Value, System.Text.Json.JsonSerializerOptions.Web) as System.Text.Json.Nodes.JsonObject ?? [];
            created["invitation"] = invitation.IsSuccess
                ? System.Text.Json.JsonSerializer.SerializeToNode(invitation.Value, System.Text.Json.JsonSerializerOptions.Web)
                : new System.Text.Json.Nodes.JsonObject { ["error"] = invitation.Error.Code };
            return Results.Created(location, created);
        }).Produces<UserDto>(StatusCodes.Status201Created);

        g.MapPatch("/{userId:guid}", async (Guid organizationId, Guid userId, UserPatchRequest? body, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(
                new PatchUserCommand(userId, IfMatch(http), body?.DisplayName, body?.Locale, body?.Timezone, body?.Attributes, body?.Email is not null || body?.Phone is not null), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : new EtagResult(result.Value);
        }).Produces<UserDto>();

        MapTransition(g, "suspend", (id, reason) => new SuspendUserCommand(id, reason));
        MapTransition(g, "activate", (id, reason) => new ReactivateUserCommand(id, reason));
        MapTransition(g, "deactivate", (id, reason) => new DeactivateUserCommand(id, reason));
        MapTransition(g, "archive", (id, reason) => new ArchiveUserCommand(id, reason));
        MapTransition(g, "restore", (id, reason) => new RestoreUserCommand(id, reason));
        g.MapPost("/{userId:guid}/invitation", async (Guid organizationId, Guid userId, HttpRequest http, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            var key = http.Headers["Idempotency-Key"].ToString();
            return NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new SendInvitationCommand(userId, string.IsNullOrEmpty(key) ? null : key), ct));
        }).Produces<InvitationDto>();

        g.MapDelete("/{userId:guid}/invitation", async (Guid organizationId, Guid userId, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(new RevokeInvitationCommand(userId), ct))).Produces<InvitationDto>();

        g.MapGet("/{userId:guid}/invitation", async (Guid organizationId, Guid userId, IOrganizationContextAccessor ctx, InvitationQueries queries, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await queries.GetAsync(userId, ct))).Produces<InvitationDto>();

        MapTransition(g, "unlock", (id, reason) => new UnlockUserCommand(id, reason));

        // The operation takes no body, and the one declared here is ignored. It is declared because every "{userId}:verb" route shares one place in the route table: beside a route that
        // takes none, a request without a Content-Type would be matched against that route alone, and the other transitions would answer 404.
        g.MapPost("/{userId:guid}:require-password-change", async (Guid organizationId, Guid userId, NoBody? ignored, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
        {
            if (NotOwn(ctx, organizationId))
            {
                return NotFound();
            }

            var result = await bus.SendAsync(new RequirePasswordChangeCommand(userId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        return app;
    }

    private static void MapTransition(RouteGroupBuilder g, string verb, Func<Guid, string?, ICommand<UserStatusDto>> command) =>
        g.MapPost($"/{{userId:guid}}:{verb}", async (Guid organizationId, Guid userId, ReasonRequest? body, IOrganizationContextAccessor ctx, ICommandBus bus, CancellationToken ct) =>
            NotOwn(ctx, organizationId) ? NotFound() : Map(await bus.SendAsync(command(userId, body?.Reason), ct))).Produces<UserStatusDto>();

    private static int? IfMatch(HttpRequest http)
    {
        var raw = http.Headers.IfMatch.FirstOrDefault()?.Trim();
        raw = raw is not null && raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
        return int.TryParse(raw?.Trim('"'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private sealed class EtagResult(Synvro.Modules.UsersCredentials.Contracts.UserDto user) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = $"\"{user.RowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"";
            await Results.Ok(user).ExecuteAsync(httpContext);
        }
    }

    private static IResult Map<T>(Result<T> result) => result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);

    private static IResult NotFound() => ProblemResults.From(Error.NotFound("organization.not_found", "No such organization."));

    private static bool NotOwn(IOrganizationContextAccessor ctx, Guid routeId) => ctx.Current?.OrganizationId.Value != routeId;
}
