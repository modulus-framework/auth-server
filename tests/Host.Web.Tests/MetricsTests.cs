using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Metrics;

namespace Synvro.Host.Web.Tests;

public class MetricsTests
{
    private static async Task<IHost> StartAsync(int metricsPort)
    {
        return await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddSynvroHttp();
                    s.AddSynvroMetrics(o => o.InternalPort = metricsPort);
                })
                .Configure(app =>
                {
                    app.UseSynvroHttp();
                    app.UseSynvroMetrics();
                    app.UseRouting();
                    app.UseEndpoints(e =>
                    {
                        e.MapGet("/things/{id}", (string id) => id);
                        e.MapSynvroMetrics();
                    });
                }))
            .StartAsync();
    }

    // FR-FND-002 / NFR-OBS-001: RED metrics per endpoint, labelled by route pattern (never the raw path), exposed only on the internal listener.
    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task Metrics_on_the_internal_port_expose_RED_series_by_route_template()
    {
        using var host = await StartAsync(metricsPort: 9464);
        var client = host.GetTestClient();
        await client.GetAsync("/things/alice@example.com");
        await client.GetAsync("/things/bob");

        var internalClient = host.GetTestClient();
        internalClient.BaseAddress = new Uri("http://localhost:9464");
        var response = await internalClient.GetAsync("/metrics");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("synvro_http_requests_total{method=\"GET\",route=\"/things/{id}\",status=\"200\"} 2", body);
        Assert.Contains("synvro_http_request_duration_seconds_count{method=\"GET\",route=\"/things/{id}\",status=\"200\"} 2", body);
        Assert.DoesNotContain("alice", body);
    }

    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task Metrics_are_not_served_on_the_public_listener()
    {
        using var host = await StartAsync(metricsPort: 9464);
        var response = await host.GetTestClient().GetAsync("/metrics");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
