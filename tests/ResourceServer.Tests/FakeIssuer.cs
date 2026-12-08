using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Synvro.ResourceServer.Tests;

/// <summary>A clock the test moves.</summary>
internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>One organization's issuer as the helper sees it over HTTP: discovery, keys and introspection, with every request counted.</summary>
internal sealed class FakeIssuer
{
    private readonly List<RsaSecurityKey> _published = [];

    public FakeIssuer(string issuer)
    {
        Issuer = issuer;
        SigningKey = NewKey("k1");
        _published.Add(SigningKey);
    }

    public string Issuer { get; }

    public RsaSecurityKey SigningKey { get; private set; }

    /// <summary>What the discovery document says the issuer is; normally <see cref="Issuer"/>.</summary>
    public string? AnnouncedIssuer { get; set; }

    public List<string> Requests { get; } = [];

    public int Count(string path) => Requests.Count(r => r == path);

    /// <summary>Answers an introspection request; by default active for the token's own audience.</summary>
    public Func<string, Task<HttpResponseMessage>> Introspection { get; set; } = _ => Task.FromResult(Json(new { active = true, aud = "https://orders.example" }));

    public string? LastIntrospectionAuthorization { get; private set; }

    /// <summary>The cancellation of the request being answered, for an answer that waits.</summary>
    public CancellationToken Aborted { get; private set; }

    public static RsaSecurityKey NewKey(string kid) => new(RSA.Create(2048)) { KeyId = kid };

    /// <summary>Publishes a new key and signs with it from now on.</summary>
    public void Rotate(string kid)
    {
        SigningKey = NewKey(kid);
        _published.Add(SigningKey);
    }

    public string Token(TestClock clock, string audience = "https://orders.example", TimeSpan? lifetime = null, string type = "at+jwt", RsaSecurityKey? key = null, string? issuer = null)
    {
        var now = clock.Now.UtcDateTime;
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Issuer,
            Audience = audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + (lifetime ?? TimeSpan.FromMinutes(10)),
            TokenType = type,
            Subject = new ClaimsIdentity([new Claim("sub", "user-1"), new Claim("scope", "orders.read")]),
            SigningCredentials = new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.RsaSha256),
        });
    }

    public async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add(path);
        switch (path)
        {
            case "/.well-known/openid-configuration":
                return Json(new { issuer = AnnouncedIssuer ?? Issuer, jwks_uri = Issuer + "connect/jwks", introspection_endpoint = Issuer + "connect/introspect" });
            case "/connect/jwks":
                return Json(new { keys = _published.Select(Jwk).ToArray() });
            case "/connect/introspect":
                LastIntrospectionAuthorization = request.Headers.Authorization?.ToString();
                Aborted = cancellationToken;
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                var token = form.Split('&').Select(p => p.Split('=')).Where(p => p[0] == "token").Select(p => Uri.UnescapeDataString(p[1])).Single();
                return await Introspection(token);
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    public static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static object Jwk(RsaSecurityKey key)
    {
        var p = key.Rsa.ExportParameters(false);
        return new { kty = "RSA", use = "sig", alg = "RS256", kid = key.KeyId, n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) };
    }
}

/// <summary>Routes requests to fake issuers by host; a request to any other host fails.</summary>
internal sealed class Issuers(params FakeIssuer[] issuers) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var issuer = issuers.SingleOrDefault(i => new Uri(i.Issuer).Authority == request.RequestUri!.Authority)
            ?? throw new HttpRequestException("no such host");
        return issuer.HandleAsync(request, cancellationToken);
    }
}
