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
}
