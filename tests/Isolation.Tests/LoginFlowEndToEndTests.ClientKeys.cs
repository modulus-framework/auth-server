using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>Client authentication with a signed assertion (private_key_jwt; FR-APP-002, AS-APP-41, AS-APP-42).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private static (SigningCredentials Signing, string Jwk) NewClientKey()
    {
        var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ec.ExportParameters(false);
        var kid = Guid.NewGuid().ToString("N");
        var jwk = JsonSerializer.Serialize(new { kty = "EC", crv = "P-256", x = Base64UrlEncoder.Encode(p.Q.X!), y = Base64UrlEncoder.Encode(p.Q.Y!), kid });
        return (new SigningCredentials(new ECDsaSecurityKey(ec) { KeyId = kid }, SecurityAlgorithms.EcdsaSha256), jwk);
    }

    private static string Assertion(string clientId, SigningCredentials key, string? jti = "", TimeSpan? lifetime = null, string typ = "client-authentication+jwt", string? audience = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = clientId };
        if (jti is not null)
        {
            claims["jti"] = jti.Length == 0 ? Guid.NewGuid().ToString() : jti;
        }

        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = clientId,
            Audience = audience ?? "https://a.auth.localhost/",
            IssuedAt = now,
            NotBefore = now,
            Expires = now + (lifetime ?? TimeSpan.FromMinutes(1)),
            TokenType = typ,
            Claims = claims,
            SigningCredentials = key,
        });
    }

    private static Dictionary<string, string> WithAssertion(string assertion, params (string Name, string Value)[] more)
    {
        var form = new Dictionary<string, string> { ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer", ["client_assertion"] = assertion };
        foreach (var (name, value) in more)
        {
            form[name] = value;
        }

        return form;
    }

    [Fact]
    [Trait("FR", "FR-APP-002")]
    [Trait("AS", "AS-APP-41")]
    [Trait("AS", "AS-APP-42")]
    public async Task A_client_with_a_registered_key_authenticates_once_per_assertion_until_the_key_is_revoked()
    {
        var created = await InOrgAAsync(bus => bus.SendAsync(new CreateApplicationCommand("Signer", "m2m", null, null, null, null, null, true)));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        var (clientId, app) = (created.Value.Application.ClientId, created.Value.Application.Id);
        var (key, jwk) = NewClientKey();
        var (other, _) = NewClientKey();
        var registered = await InOrgAAsync(bus => bus.SendAsync(new RegisterClientKeyCommand(app, jwk)));
        Assert.True(registered.IsSuccess, registered.IsFailure ? registered.Error.Code : null);

        var browser = new Browser(_host);
        async Task<(bool Ok, JsonElement Body)> Post(string path, Dictionary<string, string> form)
        {
            var response = await browser.PostAsync(path, form);
            var text = await response.Content.ReadAsStringAsync();
            return (response.IsSuccessStatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }

        Task<(bool Ok, JsonElement Body)> Token(string assertion, params (string Name, string Value)[] more) => Post("/connect/token", WithAssertion(assertion, [("grant_type", "client_credentials"), .. more]));

        // With the id named and with the id left to the assertion.
        var once = Assertion(clientId, key);
        var first = await Token(once, ("client_id", clientId));
        Assert.True(first.Ok, first.Body.ToString());
        var second = await Token(Assertion(clientId, key));
        Assert.True(second.Ok, second.Body.ToString());

        // Each of these is refused: a second use, no jti, too long a life, the wrong type, audience or key, another client's id, a secret beside it.
        foreach (var (why, refused) in new (string, (bool Ok, JsonElement Body))[]
        {
            ("replay", await Token(once, ("client_id", clientId))),
            ("no jti", await Token(Assertion(clientId, key, jti: null))),
            ("long life", await Token(Assertion(clientId, key, lifetime: TimeSpan.FromHours(1)))),
            ("plain typ", await Token(Assertion(clientId, key, typ: "JWT"))),
            ("audience", await Token(Assertion(clientId, key, audience: "https://elsewhere.example/"))),
            ("wrong key", await Token(Assertion(clientId, other))),
            ("other id", await Token(Assertion(clientId, key), ("client_id", "someone-else"))),
            ("secret too", await Token(Assertion(clientId, key), ("client_secret", "x"))),
        })
        {
            Assert.False(refused.Ok, why);
            Assert.False(refused.Body.TryGetProperty("access_token", out _), why);
        }

        // Introspection and revocation take the same proof, and refuse the same replay.
        string token = first.Body.GetProperty("access_token").GetString()!;
        var proof = Assertion(clientId, key);
        var introspected = await Post("/connect/introspect", WithAssertion(proof, ("token", token)));
        Assert.True(introspected.Ok && introspected.Body.GetProperty("active").GetBoolean(), introspected.Body.ToString());
        Assert.False((await Post("/connect/introspect", WithAssertion(proof, ("token", token)))).Ok);
        Assert.False((await Post("/connect/introspect", WithAssertion(Assertion(clientId, other), ("token", token)))).Ok);
        Assert.False((await Post("/connect/revoke", WithAssertion(Assertion(clientId, other), ("token", token)))).Ok);
        Assert.True((await Post("/connect/revoke", WithAssertion(Assertion(clientId, key), ("token", token)))).Ok);

        // A revoked key stops at once.
        Assert.True((await InOrgAAsync(bus => bus.SendAsync(new RevokeCredentialCommand(app, registered.Value.Id)))).IsSuccess);
        // Refused for the credential, not by the limit of failed attempts.
        var ended = await Token(Assertion(clientId, key));
        var endedIntrospection = await Post("/connect/introspect", WithAssertion(Assertion(clientId, key), ("token", token)));
        Assert.Equal("invalid_client", ended.Body.GetProperty("error").GetString());
        Assert.Equal("invalid_client", endedIntrospection.Body.GetProperty("error").GetString());
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _publishedKeys = new(StringComparer.Ordinal);

    private sealed class PublishedKeys(System.Collections.Concurrent.ConcurrentDictionary<string, string> sets) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(sets.TryGetValue(request.RequestUri!.AbsoluteUri, out var body)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    [Fact]
    [Trait("FR", "FR-APP-002")]
    [Trait("AS", "AS-APP-43")]
    public async Task A_client_authenticates_with_the_key_it_publishes_until_the_address_is_removed()
    {
        var created = await InOrgAAsync(bus => bus.SendAsync(new CreateApplicationCommand("Publisher", "m2m", null, null, null, null, null, true)));
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Code : null);
        var (clientId, app) = (created.Value.Application.ClientId, created.Value.Application.Id);
        var (key, jwk) = NewClientKey();
        var uri = $"https://client.example/{clientId}/jwks";

        var nothingThere = await InOrgAAsync(bus => bus.SendAsync(new SetClientJwksUriCommand(app, uri)));
        Assert.Equal("application.jwks_uri_unreachable", nothingThere.Error.Code);

        // A failed answer is not kept against the next registration, which asks again.
        _publishedKeys[uri] = $$"""{"keys":[{{jwk}}]}""";
        var set = await InOrgAAsync(bus => bus.SendAsync(new SetClientJwksUriCommand(app, uri)));
        Assert.True(set.IsSuccess, set.IsFailure ? set.Error.Code : null);

        var browser = new Browser(_host);
        async Task<HttpResponseMessage> Token() => await browser.PostAsync("/connect/token", WithAssertion(Assertion(clientId, key), ("grant_type", "client_credentials")));

        var issued = await Token();
        Assert.True(issued.IsSuccessStatusCode, await issued.Content.ReadAsStringAsync());

        Assert.True((await InOrgAAsync(bus => bus.SendAsync(new SetClientJwksUriCommand(app, null)))).IsSuccess);
        Assert.False((await Token()).IsSuccessStatusCode);
    }
}
