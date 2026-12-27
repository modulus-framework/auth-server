using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Synvro.Isolation.Tests;

public partial class RouteAuthorizationSweepTests
{
    // The committed description is what the breaking-change gate compares (FR-API-001, AS-API-01), so it must be what the code says today. A change to a route or to a
    // response type shows up here first; run with SYNVRO_UPDATE_API_DOCUMENT=1 to write the file again, and commit it.
    [Fact]
    [Trait("FR", "FR-API-001")]
    [Trait("AS", "AS-API-01")]
    public async Task The_committed_api_description_is_what_the_code_produces()
    {
        using var host = Host();
        var provider = host.Factory.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1");

        var document = await provider.GetOpenApiDocumentAsync();
        var produced = (await document.SerializeAsYamlAsync(OpenApiSpecVersion.OpenApi3_1)).ReplaceLineEndings("\n");

        var file = Path.Combine(NotificationsContractTests.RepositoryRoot(), "docs", "architecture", "api", "generated", "openapi.yaml");
        if (Environment.GetEnvironmentVariable("SYNVRO_UPDATE_API_DOCUMENT") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, produced);
        }

        Assert.True(File.Exists(file), $"{file} is missing.");
        Assert.Equal((await File.ReadAllTextAsync(file)).ReplaceLineEndings("\n"), produced);
    }

    // The same description, served to who may read it (api.read; contract getOpenApi).
    [Fact]
    [Trait("FR", "FR-API-001")]
    public async Task The_api_description_is_served_to_a_holder_of_api_read_and_to_no_one_else()
    {
        using var host = Host();
        using var client = host.Factory.CreateClient();
        var url = $"http://{_slugA}.auth.localhost/admin/v1/openapi.json";

        using var anonymous = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await MachineTokenAsync(host.Factory, "security-admin"));
        using var refused = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await MachineTokenAsync(host.Factory, "auditor"));
        using var served = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("application/json", served.Content.Headers.ContentType?.MediaType);
        var document = JsonDocument.Parse(await served.Content.ReadAsStringAsync()).RootElement;
        Assert.StartsWith("3.1", document.GetProperty("openapi").GetString(), StringComparison.Ordinal);
        Assert.True(document.GetProperty("paths").TryGetProperty("/admin/v1/openapi.json", out _));
        Assert.False(document.TryGetProperty("servers", out var servers) && servers.GetArrayLength() > 0);

        client.DefaultRequestHeaders.IfNoneMatch.Add(served.Headers.ETag!);
        using var unchanged = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
    }
}
