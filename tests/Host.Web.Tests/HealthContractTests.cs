using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Infrastructure.Health;
using Synvro.BuildingBlocks.Infrastructure.Http;

namespace Synvro.Host.Web.Tests;

/// <summary>Contract tests for specs/000-platform-foundation/contracts/openapi.yaml (HealthStatus / ComponentHealth schemas).</summary>
public class HealthContractTests
{
    private static readonly string[] States = ["up", "degraded", "down"];
    private static readonly string[] ComponentNames = ["postgres", "valkey", "openbao", "migrations"];

    private sealed class Component(string name, HealthState state) : IHealthComponent
    {
        public string Name => name;

        public Task<ComponentHealth> CheckAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ComponentHealth(name, state, state == HealthState.Up ? DateTimeOffset.UtcNow : null, state == HealthState.Up ? null : "unreachable"));
    }

    private static async Task<IHost> StartAsync(HealthState postgres)
    {
        return await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddSynvroHttp();
                    s.AddSynvroHealth();
                    s.AddSingleton<IHealthComponent>(new Component("postgres", postgres));
                    foreach (var name in ComponentNames.Skip(1))
                    {
                        s.AddSingleton<IHealthComponent>(new Component(name, HealthState.Up));
                    }
                })
                .Configure(app =>
                {
                    app.UseSynvroHttp();
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapSynvroHealth());
                }))
            .StartAsync();
    }

    private static void AssertMatchesHealthStatus(JsonElement root)
    {
        Assert.Contains(root.GetProperty("status").GetString(), States);
        Assert.False(string.IsNullOrEmpty(root.GetProperty("version").GetString()));
        Assert.True(DateTimeOffset.TryParse(root.GetProperty("checkedAt").GetString(), CultureInfo.InvariantCulture, out _));
        foreach (var c in root.GetProperty("components").EnumerateArray())
        {
            Assert.Contains(c.GetProperty("name").GetString(), ComponentNames);
            Assert.Contains(c.GetProperty("status").GetString(), States);
            if (c.TryGetProperty("lastSuccessAt", out var last) && last.ValueKind != JsonValueKind.Null)
            {
                Assert.True(DateTimeOffset.TryParse(last.GetString(), CultureInfo.InvariantCulture, out _));
            }
        }
    }

    [Theory]
    [InlineData("/health/live", HealthState.Up, HttpStatusCode.OK)]
    [InlineData("/health/ready", HealthState.Up, HttpStatusCode.OK)]
    [InlineData("/health/ready", HealthState.Down, HttpStatusCode.ServiceUnavailable)]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task Health_responses_conform_to_the_openapi_HealthStatus_schema(string path, HealthState postgres, HttpStatusCode expected)
    {
        using var host = await StartAsync(postgres);
        var response = await host.GetTestClient().GetAsync(path);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(expected, response.StatusCode);
        AssertMatchesHealthStatus(doc.RootElement);
    }

    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public void Contract_declares_the_health_paths_the_host_maps()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Synvro.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        var yaml = File.ReadAllText(Path.Combine(dir, "specs", "000-platform-foundation", "contracts", "openapi.yaml"));
        Assert.Contains("\n  /health/live:", yaml);
        Assert.Contains("\n  /health/ready:", yaml);
    }
}
