using System.Net;
using System.Net.Http.Headers;

namespace Synvro.Isolation.Tests.Protocol;

public sealed partial class AuthorizationCodeTests
{
    private const string SpaOrigin = "https://spa.example.com";

    private static HttpRequestMessage Preflight(string path, string origin, string method = "POST", string? headers = "content-type") =>
        new(HttpMethod.Options, path)
        {
            Headers =
            {
                { "Origin", origin },
                { "Access-Control-Request-Method", method },
                { "Access-Control-Request-Headers", headers ?? string.Empty },
            },
        };

    [Theory]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    [InlineData("/connect/token", "POST")]
    [InlineData("/connect/userinfo", "GET")]
    [InlineData("/connect/revoke", "POST")]
    [InlineData("/.well-known/openid-configuration", "GET")]
    [InlineData("/connect/jwks", "GET")]
    public async Task A_preflight_from_an_origin_some_application_lists_is_answered_for_that_origin_only(string path, string method)
    {
        _apps.Origins.Add(SpaOrigin);

        var response = await Client().SendAsync(Preflight(path, SpaOrigin, method));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(SpaOrigin, response.Headers.GetValues("Access-Control-Allow-Origin").Single()); // never "*"
        Assert.Contains("Origin", response.Headers.Vary);
        Assert.Contains(method, response.Headers.GetValues("Access-Control-Allow-Methods").Single().Split(", "));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials")); // bearer tokens and form posts only, no cookies
        Assert.NotEmpty(response.Headers.GetValues("Access-Control-Max-Age"));
    }

    [Theory]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    [InlineData("https://evil.example.com")]    // nobody lists it
    [InlineData("https://spa.example.com:8443")] // exact, port included
    [InlineData("http://spa.example.com")]      // exact, scheme included
    [InlineData("null")]                        // a sandboxed frame or file page
    [InlineData("*")]
    public async Task A_preflight_from_an_unregistered_origin_gets_no_cors_headers(string origin)
    {
        _apps.Origins.Add(SpaOrigin);

        var response = await Client().SendAsync(Preflight("/connect/token", origin));

        Assert.DoesNotContain(response.Headers, h => h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    public async Task A_preflight_asking_for_a_header_or_method_the_endpoint_does_not_take_is_not_approved()
    {
        _apps.Origins.Add(SpaOrigin);

        var header = await Client().SendAsync(Preflight("/connect/token", SpaOrigin, "POST", "x-evil"));
        var method = await Client().SendAsync(Preflight("/connect/token", SpaOrigin, "DELETE"));
        var getToken = await Client().SendAsync(Preflight("/connect/token", SpaOrigin, "GET"));

        foreach (var response in new[] { header, method, getToken })
        {
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    [Theory]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    [InlineData("/connect/introspect")] // a server-to-server call with a client secret
    [InlineData("/connect/authorize")]  // a browser navigation, not a script request
    [InlineData("/connect/logout")]
    [InlineData("/admin/v1/organizations")]
    public async Task Other_endpoints_never_get_cors_headers(string path)
    {
        _apps.Origins.Add(SpaOrigin);

        var response = await Client().SendAsync(Preflight(path, SpaOrigin));

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    public async Task The_real_request_of_an_allowed_origin_carries_the_origin_and_one_of_another_does_not()
    {
        _apps.Origins.Add(SpaOrigin);
        var (verifier, challenge) = Pkce();
        var code = await CodeAsync(challenge);

        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/token")
        {
            Headers = { { "Origin", SpaOrigin } },
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = "spa-app", ["redirect_uri"] = Redirect }),
        };
        var response = await Client().SendAsync(request);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(SpaOrigin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("Origin", response.Headers.Vary);

        var strange = new HttpRequestMessage(HttpMethod.Get, "/.well-known/openid-configuration") { Headers = { { "Origin", "https://evil.example.com" } } };
        var denied = await Client().SendAsync(strange);
        Assert.Equal(HttpStatusCode.OK, denied.StatusCode); // the server is not the enforcer: the browser is. It just says nothing.
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Contains("Origin", denied.Headers.Vary);
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    public async Task Another_organization_does_not_share_the_origins_of_this_one()
    {
        _apps.Origins.Add(SpaOrigin);

        var response = await Client("b").SendAsync(Preflight("/connect/token", SpaOrigin));

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    public async Task A_request_without_an_origin_is_untouched_and_a_directory_failure_gives_no_cors_headers()
    {
        _apps.Origins.Add(SpaOrigin);

        var plain = await Client().GetAsync("/.well-known/openid-configuration");
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.False(plain.Headers.Contains("Access-Control-Allow-Origin"));

        _apps.Broken = true; // fails closed: no headers, not an error page for the person
        var response = await Client().SendAsync(Preflight("/connect/token", SpaOrigin));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }
}
