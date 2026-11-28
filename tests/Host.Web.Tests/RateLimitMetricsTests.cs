using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Infrastructure.Metrics;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Web.RateLimiting;
using Synvro.Modules.Protocol.Infrastructure;

namespace Synvro.Host.Web.Tests;

/// <summary>
/// The counters that <c>deploy/prometheus/rate-limit-alerts.yml</c> and <c>refusal-audit-alerts.yml</c> watch are reported from the start, as zero. A counter that first appears already raised shows no increase, so the
/// first outage or the first refusals would raise no alert, and a missing series could not mean that nothing is scraped.
/// </summary>
public sealed class RateLimitMetricsTests
{
    [Theory]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AB-10")]
    [InlineData("synvro_rate_limit_fallback_total")]
    [InlineData("synvro_client_authentication_refused_total")]
    [InlineData("synvro_audit_refusals_limited_total")] // refusal-audit-alerts.yml
    [InlineData("synvro_audit_refusals_failed_total")]
    public async Task The_counters_the_alerts_watch_are_reported_before_anything_happens(string series)
    {
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddSynvroMetrics();
                    s.AddProtocolModule(new ProtocolOptions(RequireHttps: false)); // brings the shared limiter with it
                    s.AddRefusalAudit();
                    s.AddSingleton<IRateCounterStore>(new InMemoryRateCounterStore(TimeProvider.System));
                })
                .Configure(app => app.UseSynvroMetrics()))
            .StartAsync();

        var rendered = host.Services.GetRequiredService<PrometheusRegistry>().Render();

        // Other tests of this process may count too, so the value is not compared.
        Assert.Matches($"(?m)^{series} [0-9]+\r?$", rendered);
    }
}
