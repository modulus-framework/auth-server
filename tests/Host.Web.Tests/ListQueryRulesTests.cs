using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Web;

namespace Synvro.Host.Web.Tests;

/// <summary>What a list may be asked for (FR-API-003, AS-API-03): a page of 1 to 200 and no sorting, on the admin and account APIs.</summary>
public sealed class ListQueryRulesTests
{
    private static async Task<(HttpStatusCode Status, string? Code)> GetAsync(string url, HttpMethod? method = null)
    {
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .Configure(app =>
            {
                app.UseListQueryRules();
                app.Run(http => http.Response.WriteAsync("{}"));
            })).StartAsync();
        using var response = await host.GetTestClient().SendAsync(new HttpRequestMessage(method ?? HttpMethod.Get, url));
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (response.StatusCode, body.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    [Theory]
    [Trait("FR", "FR-API-003")]
    [Trait("AS", "AS-API-03")]
    [InlineData("/admin/v1/organizations/x/users?limit=201", "request.limit_invalid")]
    [InlineData("/admin/v1/organizations/x/users?limit=0", "request.limit_invalid")]
    [InlineData("/admin/v1/organizations/x/users?LIMIT=5000", "request.limit_invalid")]
    [InlineData("/account/v1/sessions?limit=-1", "request.limit_invalid")]
    [InlineData("/admin/v1/organizations/x/users?sort=name", "request.sort_unknown")]
    [InlineData("/account/v1/sessions?Sort=", "request.sort_unknown")]
    public async Task A_page_outside_1_to_200_and_any_sort_are_422(string url, string code) =>
        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), await GetAsync(url));

    [Theory]
    [Trait("FR", "FR-API-003")]
    [InlineData("/admin/v1/organizations/x/users?limit=1")]
    [InlineData("/admin/v1/organizations/x/users?limit=200&cursor=abc")]
    [InlineData("/admin/v1/organizations/x/users")]
    [InlineData("/connect/authorize?limit=5000&sort=name")]
    public async Task Everything_else_is_left_to_the_endpoint(string url) =>
        Assert.Equal((HttpStatusCode.OK, null), await GetAsync(url));

    [Fact]
    [Trait("FR", "FR-API-003")]
    public async Task Only_reads_are_looked_at() =>
        Assert.Equal((HttpStatusCode.OK, null), await GetAsync("/admin/v1/organizations/x/users?sort=name", HttpMethod.Post));
}
