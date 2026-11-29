using System.Net;
using System.Net.Sockets;
using System.Text;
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

public class HealthTests
{
    private sealed class FakeComponent(string name, HealthState state, TimeSpan? delay = null) : IHealthComponent
    {
        public string Name => name;

        public async Task<ComponentHealth> CheckAsync(CancellationToken cancellationToken)
        {
            if (delay is { } d)
            {
                await Task.Delay(d, cancellationToken);
            }

            return new ComponentHealth(name, state, state == HealthState.Up ? DateTimeOffset.UtcNow : null, state == HealthState.Up ? null : "unreachable");
        }
    }

    private static async Task<(HttpClient, IHost)> StartAsync(params IHealthComponent[] components)
    {
        var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddSynvroHttp();
                    s.AddSynvroHealth(o => o.ComponentTimeout = TimeSpan.FromMilliseconds(300));
                    foreach (var c in components)
                    {
                        s.AddSingleton(c);
                    }
                })
                .Configure(app =>
                {
                    app.UseSynvroHttp();
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapSynvroHealth());
                }))
            .StartAsync();
        return (host.GetTestClient(), host);
    }

    // --- AS-FND-02: all dependencies up -> 200 with each component; PostgreSQL down -> 503 naming postgres while live stays 200.
    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task Ready_returns_200_and_reports_every_component_when_all_are_up()
    {
        var (client, host) = await StartAsync(new FakeComponent("postgres", HealthState.Up), new FakeComponent("valkey", HealthState.Up), new FakeComponent("openbao", HealthState.Up), new FakeComponent("migrations", HealthState.Up));
        using (host)
        {
            var response = await client.GetAsync("/health/ready");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("up", doc.RootElement.GetProperty("status").GetString());
            var names = doc.RootElement.GetProperty("components").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
            Assert.Equal(["migrations", "openbao", "postgres", "valkey"], names.Order().ToList());
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task Ready_returns_503_naming_the_failing_component_while_live_stays_200()
    {
        var (client, host) = await StartAsync(new FakeComponent("postgres", HealthState.Down), new FakeComponent("valkey", HealthState.Up));
        using (host)
        {
            var ready = await client.GetAsync("/health/ready");
            var live = await client.GetAsync("/health/live");
            using var doc = JsonDocument.Parse(await ready.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            Assert.Equal("down", doc.RootElement.GetProperty("status").GetString());
            var postgres = doc.RootElement.GetProperty("components").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "postgres");
            Assert.Equal("down", postgres.GetProperty("status").GetString());
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task A_component_that_hangs_is_reported_down_after_the_timeout_without_blocking_readiness()
    {
        var (client, host) = await StartAsync(new FakeComponent("openbao", HealthState.Up, delay: TimeSpan.FromSeconds(30)), new FakeComponent("valkey", HealthState.Up));
        using (host)
        {
            var started = DateTime.UtcNow;
            var response = await client.GetAsync("/health/ready");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var openbao = doc.RootElement.GetProperty("components").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "openbao");
            Assert.Equal("down", openbao.GetProperty("status").GetString());
            Assert.Equal("timeout", openbao.GetProperty("detail").GetString());
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task A_throwing_component_is_reported_down_without_leaking_the_exception_text()
    {
        var (client, host) = await StartAsync(new ThrowingComponent());
        using (host)
        {
            var body = await (await client.GetAsync("/health/ready")).Content.ReadAsStringAsync();

            Assert.DoesNotContain("password=hunter2", body, StringComparison.Ordinal);
            Assert.Contains("postgres", body, StringComparison.Ordinal);
        }
    }

    private sealed class ThrowingComponent : IHealthComponent
    {
        public string Name => "postgres";

        public Task<ComponentHealth> CheckAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Host=db;Password=hunter2 refused");
    }

    // --- Real component checks (their healthy paths run against containers in the Compose checkpoint, T021).
    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task Valkey_component_is_up_when_the_server_answers_PONG_and_down_when_nothing_listens()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[64];
            _ = await stream.ReadAsync(buffer);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("+PONG\r\n"));
        });

        var up = await new ValkeyHealthComponent("127.0.0.1", port).CheckAsync(CancellationToken.None);
        await server;
        listener.Stop();
        var down = await new ValkeyHealthComponent("127.0.0.1", port).CheckAsync(CancellationToken.None);

        Assert.Equal(HealthState.Up, up.State);
        Assert.Equal(HealthState.Down, down.State);
    }

    [Theory]
    [InlineData(200, HealthState.Up, null)]
    [InlineData(429, HealthState.Up, null)]
    [InlineData(472, HealthState.Up, null)]
    [InlineData(503, HealthState.Down, "sealed")]
    [InlineData(501, HealthState.Down, "not initialised")]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task OpenBao_component_maps_the_sys_health_status_codes(int status, HealthState expected, string? detail)
    {
        var component = new OpenBaoHealthComponent(new HttpClient(new StubHandler((HttpStatusCode)status)) { BaseAddress = new Uri("http://openbao.test") });

        var result = await component.CheckAsync(CancellationToken.None);

        Assert.Equal(expected, result.State);
        Assert.Equal(detail, result.Detail);
    }

    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task Postgres_component_is_down_and_does_not_leak_the_connection_string_when_unreachable()
    {
        var component = new PostgresHealthComponent("Host=127.0.0.1;Port=1;Username=u;Password=hunter2;Database=d;Timeout=2");

        var result = await component.CheckAsync(CancellationToken.None);

        Assert.Equal(HealthState.Down, result.State);
        Assert.DoesNotContain("hunter2", result.Detail ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-02")]
    public async Task Migrations_component_is_down_while_migrations_are_pending()
    {
        var pending = await new MigrationsHealthComponent(new FakeProbe(["users:20260101_init"])).CheckAsync(CancellationToken.None);
        var clean = await new MigrationsHealthComponent(new FakeProbe([])).CheckAsync(CancellationToken.None);

        Assert.Equal(HealthState.Down, pending.State);
        Assert.Equal("pending migrations", pending.Detail);
        Assert.Equal(HealthState.Up, clean.State);
    }

    private sealed class FakeProbe(string[] pending) : IPendingMigrationsProbe
    {
        public Task<IReadOnlyList<string>> GetPendingAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(pending);
    }

    private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    // --- AS-FND-03: SIGTERM -> in-flight request completes, new requests refused, process exits within 30 s.
    [Fact]
    [Trait("FR", "FR-FND-002")]
    [Trait("AS", "AS-FND-03")]
    public async Task Shutdown_lets_an_in_flight_request_finish_and_refuses_new_ones()
    {
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.ConfigureSynvroShutdown();
        var app = builder.Build();
        app.MapGet("/slow", async () =>
        {
            started.SetResult();
            await release.Task;
            return "done";
        });
        await app.StartAsync();
        var address = app.Urls.Single();

        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var inFlight = client.GetStringAsync("/slow");
        await started.Task;

        var stop = app.StopAsync(); // what SIGTERM triggers
        await Task.Delay(300);
        // Windows takes about 2 s to report a refused connection. Only a connection error counts: an accepted second request would answer 500, because `started` is already set.
        using var late = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(10) };
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => late.GetStringAsync("/slow"));
        Assert.Equal(HttpRequestError.ConnectionError, refused.HttpRequestError);

        release.SetResult();
        Assert.Equal("done", await inFlight);
        await stop.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), builder.Services.BuildServiceProvider().GetRequiredService<Microsoft.Extensions.Options.IOptions<HostOptions>>().Value.ShutdownTimeout);
        await app.DisposeAsync();
    }
}
