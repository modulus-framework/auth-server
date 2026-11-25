using System.Net;
using System.Text.Json;

namespace Synvro.Spikes.S1;

[Trait("Spike", "S1")]
public class E1Tests
{
    [Fact]
    public async Task E1_discovery_and_jwks_follow_the_request_host()
    {
        using var host = await OrgHostFactory.StartAsync();
        foreach (var org in new[] { "a", "b" })
        {
            var client = OrgHostFactory.ClientFor(host, org);
            var response = await client.GetAsync("/.well-known/openid-configuration");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{org}: {(int)response.StatusCode} {body}");
            using var doc = JsonDocument.Parse(body);
            Assert.Equal($"https://{org}.auth.localhost/", doc.RootElement.GetProperty("issuer").GetString());
            Assert.StartsWith($"https://{org}.auth.localhost/", doc.RootElement.GetProperty("jwks_uri").GetString());

            using var jwks = JsonDocument.Parse(await client.GetStringAsync("/connect/jwks"));
            var kids = jwks.RootElement.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("kid").GetString()).ToList();
            Assert.Single(kids);
            Assert.StartsWith(org, kids[0]);
        }
    }
}
