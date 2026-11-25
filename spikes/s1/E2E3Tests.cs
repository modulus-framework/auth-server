using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Synvro.Spikes.S1;

[Trait("Spike", "S1")]
public class E2E3Tests
{
    private static async Task<string> TokenAsync(HttpClient client, string clientId, string secret)
    {
        var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = secret,
        }));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
    }

    private static async Task<TokenValidationParameters> ParametersForAsync(HttpClient client, string org)
    {
        using var jwks = JsonDocument.Parse(await client.GetStringAsync("/connect/jwks"));
        var keys = new JsonWebKeySet(jwks.RootElement.GetRawText()).GetSigningKeys();
        return new TokenValidationParameters
        {
            ValidIssuer = $"https://{org}.auth.localhost/",
            IssuerSigningKeys = keys,
            ValidateAudience = false,
            ValidateLifetime = true,
        };
    }

    // E2: a token minted for organization A is rejected when validated against B: on issuer and on signature, even when both organizations
    // use the same kid string (so the rejection is not just a kid mismatch).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task E2_token_from_organization_A_is_rejected_by_B(bool identicalKid)
    {
        using var host = await OrgHostFactory.StartAsync(keyConfig: k => k.SameKidForAllOrganizations = identicalKid ? "shared-kid" : null);
        host.Services.GetRequiredService<OrgClients>().Register("a", "client-1", "secret-a");
        var a = OrgHostFactory.ClientFor(host, "a");
        var b = OrgHostFactory.ClientFor(host, "b");

        var token = await TokenAsync(a, "client-1", "secret-a");
        var handler = new JsonWebTokenHandler();

        var ok = await handler.ValidateTokenAsync(token, await ParametersForAsync(a, "a"));
        Assert.True(ok.IsValid, ok.Exception?.Message);

        var rejected = await handler.ValidateTokenAsync(token, await ParametersForAsync(b, "b"));
        Assert.False(rejected.IsValid);

        // Signature check in isolation: B's keys with A's issuer still reject, so identical kids cannot cause acceptance.
        var parameters = await ParametersForAsync(b, "b");
        parameters.ValidIssuer = "https://a.auth.localhost/";
        var signatureOnly = await handler.ValidateTokenAsync(token, parameters);
        Assert.False(signatureOnly.IsValid);

        if (identicalKid)
        {
            // Premise check: both organizations really publish the same kid, so the rejection above came from the signature, not from kid lookup.
            Assert.Equal((await ParametersForAsync(a, "a")).IssuerSigningKeys.Single().KeyId, parameters.IssuerSigningKeys.Single().KeyId);
            Assert.IsType<SecurityTokenInvalidSignatureException>(signatureOnly.Exception);
        }
    }

    // E3: the same client_id exists in both organizations with different secrets; A's secret fails at B; tokens carry the right organization.
    [Fact]
    public async Task E3_same_client_id_in_two_organizations_is_independent()
    {
        using var host = await OrgHostFactory.StartAsync();
        var clients = host.Services.GetRequiredService<OrgClients>();
        clients.Register("a", "client-1", "secret-a");
        clients.Register("b", "client-1", "secret-b");
        var a = OrgHostFactory.ClientFor(host, "a");
        var b = OrgHostFactory.ClientFor(host, "b");

        var ta = new JsonWebToken(await TokenAsync(a, "client-1", "secret-a"));
        var tb = new JsonWebToken(await TokenAsync(b, "client-1", "secret-b"));
        Assert.Equal("a", ta.GetClaim("org").Value);
        Assert.Equal("b", tb.GetClaim("org").Value);
        Assert.Equal("https://a.auth.localhost/", ta.Issuer);
        Assert.Equal("https://b.auth.localhost/", tb.Issuer);

        var wrong = await b.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = "client-1", ["client_secret"] = "secret-a",
        }));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode); // invalid_client
    }

    // E1 / AB-01: an unknown host is refused with 421 and never served a default organization.
    [Fact]
    public async Task E1_unknown_host_gets_421_and_no_default_organization()
    {
        using var host = await OrgHostFactory.StartAsync();
        var c = host.GetTestClient();
        c.BaseAddress = new Uri("https://evil.example");
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await c.GetAsync("/.well-known/openid-configuration")).StatusCode);
    }

    // E1 at concurrency: mixed discovery and JWKS requests across both hosts never see the other organization's issuer, endpoints or keys.
    [Fact]
    public async Task E1_concurrent_mixed_requests_never_cross_organizations()
    {
        using var host = await OrgHostFactory.StartAsync();
        var violations = 0;
        using var gate = new SemaphoreSlim(128);
        await Task.WhenAll(Enumerable.Range(0, 4000).Select(async _ =>
        {
            await gate.WaitAsync();
            try
            {
                var org = Random.Shared.Next(2) == 0 ? "a" : "b";
                var client = OrgHostFactory.ClientFor(host, org);
                if (Random.Shared.Next(2) == 0)
                {
                    using var doc = JsonDocument.Parse(await client.GetStringAsync("/.well-known/openid-configuration"));
                    var r = doc.RootElement;
                    if (r.GetProperty("issuer").GetString() != $"https://{org}.auth.localhost/"
                        || !r.GetProperty("token_endpoint").GetString()!.StartsWith($"https://{org}.auth.localhost/", StringComparison.Ordinal)
                        || !r.GetProperty("jwks_uri").GetString()!.StartsWith($"https://{org}.auth.localhost/", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref violations);
                    }
                }
                else
                {
                    using var jwks = JsonDocument.Parse(await client.GetStringAsync("/connect/jwks"));
                    var kids = jwks.RootElement.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("kid").GetString()!).ToList();
                    if (kids.Count != 1 || !kids[0].StartsWith(org, StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref violations);
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }));
        Assert.Equal(0, violations);
    }
}
