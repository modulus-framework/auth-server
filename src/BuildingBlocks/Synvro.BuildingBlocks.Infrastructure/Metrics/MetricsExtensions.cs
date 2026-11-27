using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Synvro.BuildingBlocks.Infrastructure.Metrics;

public sealed class MetricsOptions
{
    /// <summary>Port of the internal listener that serves <c>/metrics</c>; requests on any other port get 404.</summary>
    public int InternalPort { get; set; } = 9464;
}

public static class MetricsExtensions
{
    private static readonly Meter HttpMeter = new("Synvro.Http");
    private static readonly Counter<long> Requests = HttpMeter.CreateCounter<long>("synvro.http.requests.total", description: "HTTP requests by method, route template and status");
    private static readonly Histogram<double> Duration = HttpMeter.CreateHistogram<double>("synvro.http.request.duration.seconds", "s", "HTTP request duration");

    public static IServiceCollection AddSynvroMetrics(this IServiceCollection services, Action<MetricsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<MetricsOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.AddSingleton<PrometheusRegistry>();
        return services;
    }

    /// <summary>Records RED metrics per endpoint. Labels use the route template, never the raw path (no PII, bounded cardinality; ADR-013).</summary>
    public static IApplicationBuilder UseSynvroMetrics(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        _ = app.ApplicationServices.GetRequiredService<PrometheusRegistry>();
        return app.Use(async (context, next) =>
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                await next(context);
            }
            finally
            {
                var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
                KeyValuePair<string, object?>[] tags =
                [
                    new("method", context.Request.Method),
                    new("route", route),
                    new("status", context.Response.StatusCode),
                ];
                Requests.Add(1, tags);
                Duration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, tags);
            }
        });
    }

    /// <summary>
    /// Maps <c>/metrics</c> (Prometheus text format), reachable only on the internal listener port. Only the port the connection arrived on decides: the <c>Host</c> header is the caller's
    /// to choose.
    /// </summary>
    public static IEndpointRouteBuilder MapSynvroMetrics(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/metrics", (HttpContext context, PrometheusRegistry registry, Microsoft.Extensions.Options.IOptions<MetricsOptions> options) =>
            context.Connection.LocalPort == options.Value.InternalPort
                ? Results.Text(registry.Render(), "text/plain; version=0.0.4; charset=utf-8")
                : Results.NotFound());
        return endpoints;
    }
}
