using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.Modules.PlatformBootstrap.Api;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.PlatformBootstrap.Application.FeatureFlags;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Tests;

/// <summary>The platform feature flag routes (FR-API-006, FR-PLT-004; AS-API-08). The store itself is tested against PostgreSQL in Isolation.Tests.</summary>
public class FeatureFlagTests
{
    private const string Url = "/admin/v1/platform/feature-flags";

    internal sealed class InMemoryFlags : IFeatureFlagStore
    {
        public List<FeatureFlagDto> Flags { get; } = [];

        public Task<IReadOnlyList<FeatureFlagDto>> ListAsync(string? afterKey, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FeatureFlagDto>>(
                [.. Flags.Where(f => afterKey is null || string.CompareOrdinal(f.Key, afterKey) > 0).OrderBy(f => f.Key, StringComparer.Ordinal).Take(limit)]);

        public Task ReplaceAsync(IReadOnlyList<FeatureFlagDto> flags, Guid? updatedBy, CancellationToken ct)
        {
            Flags.Clear();
            Flags.AddRange(flags);
            return Task.CompletedTask;
        }
    }

    private static async Task<(IHost Host, HttpClient Client, InMemoryFlags Store, RecordingAudit Audit)> StartAsync(string[] permissions, bool platformCaller = true)
    {
        var store = new InMemoryFlags();
        var audit = new RecordingAudit();
        var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddSynvroCommands();
                s.AddSingleton<IPermissionAuthorizer>(new Permissions(permissions));
                s.AddSingleton<IStepUpVerifier>(new StepUp(true));
                s.AddSingleton<IPlatformCaller>(new PlatformCallerIs(platformCaller));
                s.AddSingleton<IFeatureFlagStore>(store);
                s.AddScoped<IUnitOfWork, NoopUow>();
                s.AddSingleton<IAuditWriter>(audit);
                s.AddSingleton<ICurrentActor>(new TestActor("platform_admin"));
                s.AddSingleton<IClock, TestClock>();
                s.AddScoped<FeatureFlagQueries>();
                s.AddScoped<ICommandHandler<PutFeatureFlagsCommand, FeatureFlagPage>, PutFeatureFlagsHandler>();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.UseRouting();
                app.UseEndpoints(e => e.MapPlatformFeatureFlags());
            })).StartAsync();
        return (host, host.GetTestClient(), store, audit);
    }

    private static readonly string[] ReadAndUpdate = ["platform.settings.read", "platform.settings.update"];

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static List<string> Keys(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()!)];

    [Fact]
    [Trait("FR", "FR-API-006")]
    [Trait("AS", "AS-API-08")]
    public async Task A_replaced_set_is_read_back_in_key_order_and_audited()
    {
        var (host, client, _, audit) = await StartAsync(ReadAndUpdate);
        using var _h = host;

        var put = await client.PutAsJsonAsync(Url, new[] { new { key = "reports.pdf", enabled = true, description = (string?)"PDF reports" }, new { key = "device-flow", enabled = false, description = (string?)null } });

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(["device-flow", "reports.pdf"], Keys(await BodyAsync(put)));
        var read = await BodyAsync(await client.GetAsync(Url));
        Assert.Equal(["device-flow", "reports.pdf"], Keys(read));
        Assert.False(read.GetProperty("items")[0].GetProperty("enabled").GetBoolean());
        Assert.False(read.GetProperty("items")[0].TryGetProperty("description", out _)); // a string in the contract: left out, never null
        Assert.Equal("PDF reports", read.GetProperty("items")[1].GetProperty("description").GetString());
        Assert.Contains(audit.Records, r => r.Action == "platform.feature_flags.update");

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Url, Array.Empty<object>())).StatusCode);
        Assert.Empty(Keys(await BodyAsync(await client.GetAsync(Url))));
    }

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("AS", "AS-API-03")]
    public async Task The_list_is_paged_by_cursor()
    {
        var (host, client, store, _) = await StartAsync(ReadAndUpdate);
        using var _h = host;
        store.Flags.AddRange([new FeatureFlagDto("c", true), new FeatureFlagDto("a", true), new FeatureFlagDto("b", true)]);

        var first = await BodyAsync(await client.GetAsync(Url + "?limit=2"));
        var second = await BodyAsync(await client.GetAsync($"{Url}?limit=2&cursor={first.GetProperty("nextCursor").GetString()}"));

        Assert.Equal(["a", "b"], Keys(first));
        Assert.Equal(["c"], Keys(second));
        Assert.True(!second.TryGetProperty("nextCursor", out var next) || next.ValueKind == JsonValueKind.Null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.GetAsync(Url + "?cursor=%21%21")).StatusCode);
    }

    public static TheoryData<string> Refused() =>
    [
        """[{"key":"Upper","enabled":true}]""",
        """[{"key":"with space","enabled":true}]""",
        """[{"key":"","enabled":true}]""",
        $$"""[{"key":"a{{new string('b', 64)}}","enabled":true}]""",
        """[{"key":"a","enabled":true},{"key":"a","enabled":false}]""",
        """[{"key":"a"}]""",
        """[{"enabled":true}]""",
        """[null]""",
        $$"""[{"key":"a","enabled":true,"description":"{{new string('x', 201)}}"}]""",
        "[" + string.Join(',', Enumerable.Range(0, 101).Select(i => $$"""{"key":"f{{i}}","enabled":true}""")) + "]",
    ];

    [Theory]
    [MemberData(nameof(Refused))]
    [Trait("FR", "FR-API-006")]
    public async Task An_invalid_set_is_refused_and_nothing_changes(string body)
    {
        var (host, client, store, _) = await StartAsync(ReadAndUpdate);
        using var _h = host;
        store.Flags.Add(new FeatureFlagDto("kept", true));

        var response = await client.PutAsync(Url, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("platform.feature_flags_invalid", (await BodyAsync(response)).GetProperty("code").GetString());
        Assert.Equal("kept", Assert.Single(store.Flags).Key);
    }

    // An organization can assign the built-in auditor role, which carries platform.settings.read, so the permission alone opens nothing (BR-019).
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [Trait("FR", "FR-PLT-004")]
    [Trait("AS", "AS-PLT-07")]
    public async Task Both_routes_need_the_permission_and_a_platform_caller(bool withPermission, bool platformCaller)
    {
        var (host, client, store, _) = await StartAsync(withPermission ? ReadAndUpdate : [], platformCaller);
        using var _h = host;

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url, new[] { new { key = "a", enabled = true } })).StatusCode);
        Assert.Empty(store.Flags);
    }

    [Fact]
    [Trait("FR", "FR-PLT-004")]
    public async Task Reading_does_not_allow_changing()
    {
        var (host, client, _, _) = await StartAsync(["platform.settings.read"]);
        using var _h = host;

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url, Array.Empty<object>())).StatusCode);
    }
}
