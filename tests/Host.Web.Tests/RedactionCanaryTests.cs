using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Metrics;

namespace Synvro.Host.Web.Tests;

/// <summary>Canary corpus (security-baseline "Redaction", Constitution IV): secrets sent in or raised by a request must never surface in
/// error bodies, metrics, or logs. X-Correlation-Id is caller-chosen and only token-shaped values are filtered (see CorrelationIdRedactionTests). Later modules extend <see cref="Corpus"/> and add their own surfaces.</summary>
public class RedactionCanaryTests
{
    public static readonly string[] Corpus =
    [
        "Pa55w0rd!",
        "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJjYW5hcnkifQ.c2lnbmF0dXJl",
        "-----BEGIN PRIVATE KEY-----",
        "recovery-code-7Q4X-9ZK2",
        "s3cr3t-client-secret-canary",
    ];

    private sealed class CaptureProvider : ILoggerProvider, ILogger
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add(formatter(state, exception) + (exception is null ? string.Empty : " | exception type: " + exception.GetType().FullName));
            }
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-003")]
    [Trait("AS", "AS-FND-04")]
    public async Task Canary_secrets_never_appear_in_error_bodies_metrics_or_logs()
    {
        var logs = new CaptureProvider();
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureLogging(l => l.AddProvider(logs))
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    s.AddSynvroHttp();
                    s.AddSynvroMetrics(o => o.InternalPort = 9464);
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
                        e.MapPost("/boom", () => { throw new InvalidOperationException("db password " + Corpus[0]); });
                        e.MapSynvroMetrics();
                    });
                }))
            .StartAsync();

        var client = host.GetTestClient();
        var bodies = new List<string>();
        foreach (var canary in Corpus)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/boom?token=" + Uri.EscapeDataString(canary))
            {
                Content = new StringContent(canary),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Uri.EscapeDataString(canary));
            bodies.Add(await (await client.SendAsync(request)).Content.ReadAsStringAsync());
            bodies.Add(await (await client.GetAsync("/" + Uri.EscapeDataString(canary))).Content.ReadAsStringAsync());
        }

        var internalClient = host.GetTestClient();
        internalClient.BaseAddress = new Uri("http://localhost:9464");
        bodies.Add(await internalClient.GetStringAsync("/metrics"));

        string[] surfaces = [.. bodies, .. logs.Lines];
        foreach (var canary in Corpus)
        {
            var leaked = surfaces.FirstOrDefault(s => s.Contains(canary, StringComparison.Ordinal) || s.Contains(Uri.EscapeDataString(canary), StringComparison.Ordinal));
            Assert.True(leaked is null, $"canary leaked: {leaked}");
        }
    }
}

public class CorrelationIdRedactionTests
{
    [Theory]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJjYW5hcnkifQ.c2lnbmF0dXJl")]
    [Trait("FR", "FR-FND-004")]
    [Trait("AS", "AS-FND-05")]
    public void Token_shaped_values_are_not_well_formed_correlation_ids(string value) =>
        Assert.False(Synvro.BuildingBlocks.Infrastructure.Http.CorrelationId.IsWellFormed(value));
}
