using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Synvro.BuildingBlocks.Infrastructure.Health;

public static class HealthExtensions
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IServiceCollection AddSynvroHealth(this IServiceCollection services, Action<HealthOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<HealthOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.AddSingleton<HealthService>();
        return services;
    }

    /// <summary>Maps <c>/health/live</c> (no dependency checks) and <c>/health/ready</c> (PostgreSQL, Valkey, OpenBao, migrations).</summary>
    public static IEndpointRouteBuilder MapSynvroHealth(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/health/live", () => Results.Json(
            new HealthReport(HealthState.Up, [], "live", DateTimeOffset.UtcNow), Json));

        endpoints.MapGet("/health/ready", async (HealthService service, CancellationToken cancellationToken) =>
        {
            var report = await service.CheckReadinessAsync(cancellationToken);
            return Results.Json(report, Json, statusCode: report.Status == HealthState.Down
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status200OK);
        });

        return endpoints;
    }

    /// <summary>On SIGTERM stop accepting, finish in-flight requests, and exit within 30 seconds (FR-FND-002).</summary>
    public static TBuilder ConfigureSynvroShutdown<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
        return builder;
    }
}
