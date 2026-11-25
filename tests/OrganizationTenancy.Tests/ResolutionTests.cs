using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class ResolutionTests
{
    private sealed class FakeDirectory : IOrganizationDirectory
    {
        public Dictionary<string, ResolvedOrganization> Hosts { get; } = new(StringComparer.Ordinal);

        public int Lookups { get; private set; }

        public Task<ResolvedOrganization?> FindByHostnameAsync(string hostname, CancellationToken ct)
        {
            Lookups++;
            return Task.FromResult(Hosts.GetValueOrDefault(hostname));
        }
    }

    private sealed class ManualClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private static readonly Guid AcmeId = Guid.Parse("01920000-0000-7000-8000-00000000000a");
    private static readonly Guid GlobexId = Guid.Parse("01920000-0000-7000-8000-00000000000b");

    private static ResolvedOrganization Org(Guid id, string slug, string status = "Active") => new(id, slug, $"https://{slug}.auth.localhost/", status);

    private static FakeDirectory Directory(string status = "Active")
    {
        var d = new FakeDirectory();
        d.Hosts["acme.auth.localhost"] = Org(AcmeId, "acme", status);
        d.Hosts["globex.auth.localhost"] = Org(GlobexId, "globex");
        return d;
    }

    private static async Task<(HttpClient Client, IHost Host)> StartAsync(FakeDirectory directory, ManualClock clock)
    {
        var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddSingleton<IClock>(clock);
                s.AddSingleton<IOrganizationDirectory>(directory);
                s.AddScoped<OrganizationContextAccessor>();
                s.AddScoped<IOrganizationContextAccessor>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddScoped<IOrganizationContextSetter>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
                s.AddSingleton<OrganizationResolver>();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.UseMiddleware<OrganizationResolutionMiddleware>();
                app.UseRouting();
                app.UseEndpoints(e =>
                {
                    e.MapGet("/whoami", (IOrganizationContextAccessor a) => a.Current is { } c ? Results.Json(new { id = c.OrganizationId.Value, slug = c.Slug, issuer = c.Issuer }) : Results.Json(new { id = (Guid?)null }));
                    e.MapGet("/health/live", () => "live");
                });
            })).StartAsync();
        return (host.GetTestClient(), host);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string host, string path = "/whoami", Dictionary<string, string>? headers = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "http://" + host + path);
        foreach (var (k, v) in headers ?? [])
        {
            request.Headers.TryAddWithoutValidation(k, v);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task A_known_active_host_sets_the_organization_context()
    {
        var (client, host) = await StartAsync(Directory(), new ManualClock());
        using var disposeHost = host;

        var response = await GetAsync(client, "acme.auth.localhost");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(AcmeId, json.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("acme", json.RootElement.GetProperty("slug").GetString());
    }

    [Theory]
    [InlineData("Acme.Auth.Localhost")]
    [InlineData("acme.auth.localhost:8443")]
    [Trait("FR", "FR-RLM-004")]
    public async Task The_host_is_normalised_before_the_lookup(string hostHeader)
    {
        var (client, host) = await StartAsync(Directory(), new ManualClock());
        using var disposeHost = host;

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, hostHeader)).StatusCode);
    }

    // --- AS-RLM-08: an unknown Host gives 421 with problem details and never falls back to another organization.
    [Theory]
    [InlineData("evil.example")]
    [InlineData("auth.localhost")]
    [InlineData("10.0.0.1")]
    [InlineData("bad_host.auth.localhost")]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-08")]
    public async Task An_unknown_host_gets_421_and_no_organization_fallback(string hostHeader)
    {
        var directory = Directory();
        var (client, host) = await StartAsync(directory, new ManualClock());
        using var disposeHost = host;

        var response = await GetAsync(client, hostHeader);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
        Assert.Equal("organization.unknown_host", json.RootElement.GetProperty("code").GetString());
        Assert.True(json.RootElement.TryGetProperty("correlationId", out _));
    }

    // --- AS-RLM-09: X-Forwarded-Host from an untrusted peer is ignored; the real Host decides.
    [Fact]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-09")]
    public async Task X_Forwarded_Host_is_ignored_when_the_peer_is_not_trusted()
    {
        var (client, host) = await StartAsync(Directory(), new ManualClock());
        using var disposeHost = host;

        var spoofedUnknown = await GetAsync(client, "evil.example", headers: new() { ["X-Forwarded-Host"] = "acme.auth.localhost" });
        var spoofedOther = await GetAsync(client, "acme.auth.localhost", headers: new() { ["X-Forwarded-Host"] = "globex.auth.localhost", ["Forwarded"] = "host=globex.auth.localhost" });
        using var json = JsonDocument.Parse(await spoofedOther.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.MisdirectedRequest, spoofedUnknown.StatusCode);
        Assert.Equal(AcmeId, json.RootElement.GetProperty("id").GetGuid());
    }

    // State machine: only Active serves traffic; every other status is refused before anything else runs.
    [Theory]
    [InlineData("Provisioning")]
    [InlineData("Suspended")]
    [InlineData("Archived")]
    [InlineData("PendingDeletion")]
    [InlineData("Deleted")]
    [Trait("FR", "FR-RLM-004")]
    public async Task A_non_active_organization_is_refused_with_403(string status)
    {
        var (client, host) = await StartAsync(Directory(status), new ManualClock());
        using var disposeHost = host;

        var response = await GetAsync(client, "acme.auth.localhost");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("organization.unavailable", body);
        Assert.DoesNotContain(status, body); // the refusal does not reveal the lifecycle state to the caller
    }

    // Health and metrics are host-agnostic (probes use 127.0.0.1) and are never resolved.
    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task Health_endpoints_bypass_resolution()
    {
        var directory = Directory();
        var (client, host) = await StartAsync(directory, new ManualClock());
        using var disposeHost = host;

        var response = await GetAsync(client, "127.0.0.1", "/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, directory.Lookups);
    }

    // Negative lookups are cached for 30 s, positive ones for 5 s so a suspension takes effect within 5 s (spec section 7).
    [Fact]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-05")]
    public async Task Lookups_are_cached_with_a_short_positive_and_a_longer_negative_ttl()
    {
        var directory = Directory();
        var clock = new ManualClock();
        var (client, host) = await StartAsync(directory, clock);
        using var disposeHost = host;

        await GetAsync(client, "acme.auth.localhost");
        await GetAsync(client, "acme.auth.localhost");
        Assert.Equal(1, directory.Lookups);

        // The organization is suspended: within 5 s it may still be served from the cache, after 5 s it is refused.
        directory.Hosts["acme.auth.localhost"] = Org(AcmeId, "acme", "Suspended");
        clock.UtcNow += TimeSpan.FromSeconds(4);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "acme.auth.localhost")).StatusCode);
        clock.UtcNow += TimeSpan.FromSeconds(2);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(client, "acme.auth.localhost")).StatusCode);

        // Unknown hosts: one lookup per 30 s no matter how many requests (no database hammering by scanners).
        var before = directory.Lookups;
        for (var i = 0; i < 20; i++)
        {
            await GetAsync(client, "nobody.example");
        }

        Assert.Equal(before + 1, directory.Lookups);
        clock.UtcNow += TimeSpan.FromSeconds(31);
        await GetAsync(client, "nobody.example");
        Assert.Equal(before + 2, directory.Lookups);
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task Explicit_invalidation_applies_a_status_change_immediately()
    {
        var directory = Directory();
        var (client, host) = await StartAsync(directory, new ManualClock());
        using var disposeHost = host;
        await GetAsync(client, "acme.auth.localhost");

        directory.Hosts["acme.auth.localhost"] = Org(AcmeId, "acme", "Suspended");
        host.Services.GetRequiredService<OrganizationResolver>().Invalidate(AcmeId);

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(client, "acme.auth.localhost")).StatusCode);
    }
}
