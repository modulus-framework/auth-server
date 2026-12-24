using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.OidcFederation.Application;
using Synvro.Modules.OidcFederation.Domain;

namespace Synvro.Modules.OidcFederation.Infrastructure;

/// <summary>Providers' signing keys, kept for a while. One provider's keys are fetched again at most once a minute, whatever key id a token names.</summary>
public sealed class ProviderKeyCache(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (IList<SecurityKey> Keys, DateTimeOffset FetchedAt, DateTimeOffset? RefreshedAt)> _entries = new(StringComparer.Ordinal);

    /// <param name="refresh">True after a token named a key that is not held (the provider rotated, AS-FED-03).</param>
    public async Task<IList<SecurityKey>?> GetAsync(string uri, bool refresh, Func<Task<IList<SecurityKey>?>> fetch)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var now = time.GetUtcNow();
        var known = _entries.TryGetValue(uri, out var held);
        if (known && (refresh ? now - held.RefreshedAt < RefreshEvery : now - held.FetchedAt < Lifetime))
        {
            return held.Keys;
        }

        if (await fetch() is not { } keys)
        {
            return null;
        }

        _entries[uri] = (keys, now, refresh ? now : known ? held.RefreshedAt : null);
        return keys;
    }
}

/// <inheritdoc cref="IProviderClient"/>
public sealed partial class ProviderClient(IHttpClientFactory clients, ProviderKeyCache cache, ILogger<ProviderClient> logger, ISecretResolver? secrets = null) : IProviderClient
{
    public const int MaxBytes = 256 * 1024;

    // Asked afresh every time: keys still held from an earlier sign-in say nothing about whether the provider answers now (AS-FED-09).
    public async Task<bool> IsReachableAsync(StoredProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var uri = provider.Metadata.JwksUri!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProviderDiscovery.Timeout);
        try
        {
            return await KeysAsync(uri, timeout.Token) is not null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(provider.Provider.Alias, "timeout") is not null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidOperationException or ArgumentException)
        {
            return Failed(provider.Provider.Alias, ex.GetType().Name) is not null;
        }
    }

    public async Task<ExternalIdentity?> ExchangeAsync(StoredProvider provider, string code, string redirectUri, string codeVerifier, string nonce, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var p = provider.Provider;
        if (secrets is null || provider.SecretRef is null)
        {
            return Failed(p.Alias, "no_secret_store");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProviderDiscovery.Timeout);
        try
        {
            var secret = await secrets.ResolveAsync(provider.SecretRef, timeout.Token);
            if (await TokenAsync(provider, secret, code, redirectUri, codeVerifier, timeout.Token) is not { } idToken)
            {
                return Failed(p.Alias, "token_endpoint");
            }

            var handler = new JsonWebTokenHandler { MapInboundClaims = false };
            var result = await ValidateAsync(handler, provider, idToken, refresh: false, timeout.Token);
            if (result is { IsValid: false, Exception: SecurityTokenSignatureKeyNotFoundException })
            {
                result = await ValidateAsync(handler, provider, idToken, refresh: true, timeout.Token);
            }

            return result is { IsValid: true, SecurityToken: JsonWebToken token } && Read(token, p.ClientId, nonce) is { } identity ? identity : Failed(p.Alias, "id_token");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(p.Alias, "timeout");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidOperationException or ArgumentException)
        {
            return Failed(p.Alias, ex.GetType().Name);
        }
    }

    private async Task<string?> TokenAsync(StoredProvider provider, string secret, string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
            ["client_id"] = provider.Provider.ClientId,
        };
        // client_secret_basic unless the provider offers only the form field (spec 014, decision 2).
        var methods = provider.Metadata.TokenEndpointAuthMethods;
        var post = methods is not null && !methods.Contains("client_secret_basic") && methods.Contains("client_secret_post");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(provider.Metadata.TokenEndpoint!));
        if (post)
        {
            form["client_secret"] = secret;
        }
        else
        {
            // RFC 6749 section 2.3.1: both parts are form-encoded first.
            var pair = $"{Uri.EscapeDataString(provider.Provider.ClientId)}:{Uri.EscapeDataString(secret)}";
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(pair)));
        }

        request.Content = new FormUrlEncodedContent(form);
        using var client = clients.CreateClient(ProviderDiscovery.HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK || await ReadCappedAsync(response.Content, cancellationToken) is not { } body)
        {
            return null;
        }

        using var json = JsonDocument.Parse(body);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("id_token", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
    }

    private async Task<TokenValidationResult> ValidateAsync(JsonWebTokenHandler handler, StoredProvider provider, string idToken, bool refresh, CancellationToken cancellationToken)
    {
        var uri = provider.Metadata.JwksUri!;
        var keys = await cache.GetAsync(uri, refresh, () => KeysAsync(uri, cancellationToken));
        return await handler.ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = provider.Provider.Issuer,
            ValidAudience = provider.Provider.ClientId,
            IssuerSigningKeys = keys ?? [],
            ValidAlgorithms = IdentityProvider.SigningAlgorithms,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
        });
    }

    private async Task<IList<SecurityKey>?> KeysAsync(string uri, CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(ProviderDiscovery.HttpClientName);
        using var response = await client.GetAsync(new Uri(uri), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return response.StatusCode == HttpStatusCode.OK && await ReadCappedAsync(response.Content, cancellationToken) is { } body
            ? new JsonWebKeySet(Encoding.UTF8.GetString(body)).GetSigningKeys()
            : null;
    }

    /// <summary>The claims sign-in relies on; the nonce must be this browser's, and a token for several audiences must name us as the authorized party.</summary>
    private static ExternalIdentity? Read(JsonWebToken token, string clientId, string nonce)
    {
        if (!token.TryGetPayloadValue<string>("nonce", out var sent) || sent != nonce || token.Subject is not { Length: > 0 and <= 255 } subject
            || (token.TryGetPayloadValue<string>("azp", out var azp) ? azp != clientId : token.Audiences.Count() > 1))
        {
            return null;
        }

        string? email = token.TryGetPayloadValue<string>("email", out var e) && e.Length <= 254 ? e : null;
        // Some providers send the boolean as text.
        var verified = token.TryGetPayloadValue<object>("email_verified", out var v) && (v is true || v is "true");
        return new ExternalIdentity(subject, email, verified, token.TryGetPayloadValue<string>("name", out var name) ? name : null, Scalars(token));
    }

    private static Dictionary<string, JsonElement> Scalars(JsonWebToken token)
    {
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.EncodedPayload));
        var claims = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var claim in payload.RootElement.EnumerateObject())
        {
            if (claim.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                || (claim.Value.ValueKind == JsonValueKind.String && claim.Value.GetString()!.Length <= 1024))
            {
                claims[claim.Name] = claim.Value.Clone();
            }
        }

        return claims;
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[MaxBytes + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return length > MaxBytes ? null : buffer[..length];
    }

    private ExternalIdentity? Failed(string alias, string reason)
    {
        LogFailed(logger, alias, reason);
        return null;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Sign-in with provider {Alias} failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string alias, string reason);
}
