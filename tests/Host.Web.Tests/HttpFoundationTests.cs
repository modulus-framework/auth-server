using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Web;

namespace Synvro.Host.Web.Tests;

public class HttpFoundationTests
{
    private static async Task<(HttpClient Client, IHost Host, CapturingLoggerProvider Logs)> StartAsync()
    {
        var logs = new CapturingLoggerProvider();
        var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureLogging(l => l.AddProvider(logs))
                .ConfigureServices(s => { s.AddRouting(); s.AddSynvroHttp(); })
                .Configure(app =>
                {
                    app.UseSynvroHttp();
                    app.UseRouting();
                    app.UseEndpoints(e =>
                    {
                        e.MapGet("/boom", (HttpContext _) => throw new InvalidOperationException("secret-detail: password=hunter2"));
                        e.MapGet("/conflict", () => ProblemResults.From(Error.Conflict("organization.slug_taken", "The slug is already used.")));
                        e.MapGet("/validation", () => ProblemResults.From(Error.Validation("request.invalid", "Bad input.")));
                        e.MapGet("/validation-details", () => ProblemResults.From(Error.Validation("validation.failed", "Invalid.", [new ErrorDetail("name", "required", "Name is required.")])));
                        e.MapGet("/correlation", (ICorrelationContext c) => c.Id);
                        e.MapGet("/ok", (ILogger<HttpFoundationTests> log) => { log.LogInformation("handled"); return Results.Ok(); });
                    });
                }))
            .StartAsync();
        return (host.GetTestClient(), host, logs);
    }

    // --- AS-FND-04: any failing request is application/problem+json with stable code, traceId, correlationId, no stack trace.
    [Theory]
    [InlineData("/does-not-exist", 404, "resource.not_found")]
    [InlineData("/boom", 500, "internal.error")]
    [InlineData("/conflict", 409, "organization.slug_taken")]
    [InlineData("/validation", 422, "request.invalid")]
    [Trait("FR", "FR-FND-003")]
    [Trait("AS", "AS-FND-04")]
    public async Task Failing_requests_return_problem_json_with_stable_code_and_ids(string path, int status, string code)
    {
        var (client, host, _) = await StartAsync();
        using (host)
        {
            var response = await client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            Assert.Equal(code, root.GetProperty("code").GetString());
            Assert.Equal(status, root.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("traceId").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("correlationId").GetString()));
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-003")]
    [Trait("AS", "AS-FND-04")]
    public async Task Validation_problems_list_each_failing_field()
    {
        var (client, host, _) = await StartAsync();
        using (host)
        {
            using var doc = JsonDocument.Parse(await (await client.GetAsync("/validation-details")).Content.ReadAsStringAsync());

            var error = doc.RootElement.GetProperty("errors").EnumerateArray().Single();
            Assert.Equal("name", error.GetProperty("field").GetString());
            Assert.Equal("required", error.GetProperty("code").GetString());
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-003")]
    [Trait("AS", "AS-FND-04")]
    public async Task Unhandled_exceptions_never_leak_stack_traces_or_exception_text()
    {
        var (client, host, _) = await StartAsync();
        using (host)
        {
            var body = await (await client.GetAsync("/boom")).Content.ReadAsStringAsync();

            Assert.DoesNotContain("hunter2", body, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-detail", body, StringComparison.Ordinal);
            Assert.DoesNotContain("InvalidOperationException", body, StringComparison.Ordinal);
            Assert.DoesNotContain(" at ", body, StringComparison.Ordinal);
            Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    // --- AS-FND-05: malformed X-Correlation-Id is replaced; the id appears in response, logs, traces and the correlation context.
    [Fact]
    [Trait("FR", "FR-FND-004")]
    [Trait("AS", "AS-FND-05")]
    public async Task Well_formed_correlation_id_is_accepted_and_echoed()
    {
        var (client, host, _) = await StartAsync();
        using (host)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/correlation");
            request.Headers.Add("X-Correlation-Id", "abc-12345.XYZ_6");

            var response = await client.SendAsync(request);

            Assert.Equal("abc-12345.XYZ_6", response.Headers.GetValues("X-Correlation-Id").Single());
            Assert.Equal("abc-12345.XYZ_6", await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has spaces in it 123")]
    [InlineData("inject\u0001control-chars")]
    [InlineData("a-very-long-correlation-id-that-exceeds-the-sixty-four-character-limit-by-far-xxxxxxxx")]
    [Trait("FR", "FR-FND-004")]
    [Trait("AS", "AS-FND-05")]
    public async Task Malformed_correlation_id_is_replaced_by_a_generated_one(string supplied)
    {
        var (client, host, _) = await StartAsync();
        using (host)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/correlation");
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", supplied);

            var response = await client.SendAsync(request);
            var id = response.Headers.GetValues("X-Correlation-Id").Single();

            Assert.NotEqual(supplied, id);
            Assert.Matches("^[A-Za-z0-9._-]{8,64}$", id);
            Assert.Equal(id, await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-004")]
    [Trait("AS", "AS-FND-05")]
    public async Task Correlation_id_appears_in_log_scopes_traces_and_error_bodies()
    {
        var (client, host, logs) = await StartAsync();
        using (host)
        {
            var tagged = new List<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a => { if (a.GetTagItem("correlation_id") is string id) tagged.Add(id); },
            };
            ActivitySource.AddActivityListener(listener);

            var request = new HttpRequestMessage(HttpMethod.Get, "/ok");
            request.Headers.Add("X-Correlation-Id", "corr-id-12345678");
            await client.SendAsync(request);

            var errorRequest = new HttpRequestMessage(HttpMethod.Get, "/conflict");
            errorRequest.Headers.Add("X-Correlation-Id", "corr-id-12345678");
            var error = await (await client.SendAsync(errorRequest)).Content.ReadAsStringAsync();

            Assert.Contains(logs.Scopes, s => s.TryGetValue("CorrelationId", out var v) && (string?)v == "corr-id-12345678");
            Assert.Contains("corr-id-12345678", tagged);
            Assert.Contains("corr-id-12345678", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-004")]
    [Trait("AS", "AS-FND-05")]
    public async Task Every_response_carries_the_correlation_header()
    {
        var (client, host, _) = await StartAsync();
        using (host)
        {
            var notFound = await client.GetAsync("/does-not-exist");
            Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
            Assert.True(notFound.Headers.Contains("X-Correlation-Id"));
        }
    }
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public List<IReadOnlyDictionary<string, object?>> Scopes { get; } = [];

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                owner.Scopes.Add(pairs.ToDictionary(p => p.Key, p => p.Value));
            }

            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }
}
