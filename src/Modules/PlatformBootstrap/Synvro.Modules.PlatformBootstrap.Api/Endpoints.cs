using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Web;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Application.FeatureFlags;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Api;

/// <summary>Endpoints of module 002 (<c>contracts/openapi.yaml</c>). Settings, maintenance, health, statistics and break-glass arrive with their requirements.</summary>
public static class PlatformEndpoints
{
    public static IEndpointRouteBuilder MapPlatformBootstrapApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapPost("/setup/owner", async (SetupOwnerRequest body, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new CompleteSetupCommand(body?.SetupToken, body?.Email, body?.DisplayName, body?.Password), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created("/admin/v1/platform/admins", result.Value);
        });

        var g = app.MapGroup("/admin/v1/platform");

        g.MapGet("/admins", async (int? limit, PlatformAdminQueries q, CancellationToken ct) =>
        {
            var result = await q.ListAsync(limit, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(new { items = result.Value, nextCursor = (string?)null });
        });

        g.MapPost("/admins", async (PlatformAdminCreate body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new InvitePlatformAdminCommand(body?.Email, body?.Role, http.Headers["Idempotency-Key"].FirstOrDefault()), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Created($"/admin/v1/platform/admins/{result.Value.Id}", result.Value);
        });

        g.MapPost("/admins/{adminId:guid}/invitation:resend", async (Guid adminId, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new ResendPlatformAdminInvitationCommand(adminId), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        });

        g.MapPatch("/admins/{adminId:guid}", async (Guid adminId, PlatformAdminPatch body, HttpRequest http, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new UpdatePlatformAdminCommand(adminId, body?.Role, body?.Status, IfMatch(http)), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        });

        app.MapPlatformFeatureFlags();
        return app;
    }

    /// <summary>FR-API-006: the platform's feature flags.</summary>
    public static IEndpointRouteBuilder MapPlatformFeatureFlags(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/admin/v1/platform/feature-flags", async (int? limit, string? cursor, FeatureFlagQueries q, CancellationToken ct) =>
        {
            var result = await q.ListAsync(limit, cursor, ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        });

        app.MapPut("/admin/v1/platform/feature-flags", async (FeatureFlagInput?[]? body, ICommandBus bus, CancellationToken ct) =>
        {
            var result = await bus.SendAsync(new PutFeatureFlagsCommand(body), ct);
            return result.IsFailure ? ProblemResults.From(result.Error) : Results.Ok(result.Value);
        });

        return app;
    }

    private static int? IfMatch(HttpRequest http)
    {
        var raw = http.Headers.IfMatch.FirstOrDefault()?.Trim();
        if (raw is null)
        {
            return null;
        }

        raw = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
        return int.TryParse(raw.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
