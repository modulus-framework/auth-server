using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.OidcFederation.Application;
using Synvro.Modules.OidcFederation.Infrastructure;

namespace Synvro.Modules.OidcFederation.Tests;

/// <summary>FR-FED-005, AS-FED-07: what the server will fetch for a registration, and how much of the answer it reads.</summary>
[Trait("FR", "FR-FED-005")]
[Trait("AS", "AS-FED-07")]
public sealed class ProviderDiscoveryTests
{
    private sealed class Answer(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    [Theory]
    [InlineData("https://127.0.0.1/.well-known/openid-configuration")]
    [InlineData("https://localhost/.well-known/openid-configuration")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/x")]
    public async Task An_address_inside_the_network_is_not_fetched(string url)
    {
        // The handler exactly as the module registers it.
        var services = new ServiceCollection();
        services.AddOidcFederationModule(allowPrivateNetworks: false, "secret");
        await using var provider = services.BuildServiceProvider();

        var result = await new ProviderDiscovery(provider.GetRequiredService<IHttpClientFactory>()).FetchAsync(url, CancellationToken.None);

        Assert.Equal("idp.discovery_failed", result.Error.Code);
    }

    [Fact]
    public async Task An_answer_over_the_cap_is_refused_and_one_under_it_is_read()
    {
        static HttpResponseMessage Json(int padding) => new(HttpStatusCode.OK) { Content = new StringContent($$"""{"issuer":"https://idp.example","x":"{{new string('a', padding)}}"}""") };
        var discovery = (int padding) => (IProviderDiscovery)new ProviderDiscovery(new Answer(_ => Json(padding)));

        Assert.Equal("https://idp.example", (await discovery(100).FetchAsync("https://idp.example/d", CancellationToken.None)).Value.Issuer);
        Assert.True((await discovery(ProviderDiscovery.MaxBytes).FetchAsync("https://idp.example/d", CancellationToken.None)).IsFailure);
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Anything_but_an_answer_is_a_failure(HttpStatusCode status)
    {
        var discovery = new ProviderDiscovery(new Answer(_ => new HttpResponseMessage(status) { Content = new StringContent("{}") }));

        Assert.True((await discovery.FetchAsync("https://idp.example/d", CancellationToken.None)).IsFailure);
    }
}
