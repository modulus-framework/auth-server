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
                    app.Use((context, next) =>
                    {
                        context.Connection.LocalPort = context.Request.Host.Port ?? 80; // the in-memory server has no ports of its own
                        return next(context);
                    });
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

    // Real listeners: only they have the port a connection arrived on, which is what must decide. The caller chooses the Host header.
    [Theory]
    [InlineData(null)]
    [InlineData("localhost:{0}")]
    [InlineData("platform.auth.localhost:{0}")]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task On_real_listeners_only_a_connection_to_the_internal_port_gets_metrics_whatever_its_Host_says(string? hostHeader)
    {
        var internalPort = FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0);
            k.Listen(IPAddress.Loopback, internalPort);
        });
        builder.Services.AddSynvroMetrics(o => o.InternalPort = internalPort);
        await using var app = builder.Build();
        app.MapSynvroMetrics();
        await app.StartAsync();
        var publicAddress = app.Urls.Select(u => new Uri(u)).Single(u => u.Port != internalPort);
        using var client = new HttpClient();

        async Task<HttpStatusCode> GetAsync(Uri address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "/metrics"));
            request.Headers.Host = hostHeader is null ? null : string.Format(System.Globalization.CultureInfo.InvariantCulture, hostHeader, internalPort);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.NotFound, await GetAsync(publicAddress));
        // And the scraper is served under whatever name it uses.
        Assert.Equal(HttpStatusCode.OK, await GetAsync(new Uri($"http://127.0.0.1:{internalPort}")));
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
