using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Infrastructure;

namespace Synvro.Applications.Tests;

/// <summary>The key set address of a client (FR-APP-002, AS-APP-04).</summary>
public sealed class ClientJwksUriTests
{
    [Theory]
    [InlineData("https://127.0.0.1/jwks")]
    [InlineData("https://10.0.0.5/jwks")]
    [InlineData("https://169.254.169.254/jwks")]
    [InlineData("https://[::1]/jwks")]
    [InlineData("https://localhost/jwks")]
    [Trait("FR", "FR-APP-002")]
    [Trait("AS", "AS-APP-04")]
    public async Task An_address_in_the_private_network_is_refused(string uri)
    {
        var services = new ServiceCollection();
        services.AddApplicationsModule(new ClientSecretPepperOptions(Convert.ToBase64String(new byte[32])));
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<IClientKeySource>().FetchAsync(uri, CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal("application.jwks_uri_unreachable", result.Error.Code);
    }
}
