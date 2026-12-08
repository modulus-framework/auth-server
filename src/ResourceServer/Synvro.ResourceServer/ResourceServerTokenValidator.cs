using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Synvro.ResourceServer;

/// <summary>
/// Checks Synvro access tokens for one API (FR-OID-009, FR-OID-010). One instance per API, kept for the application's life: it caches the issuers' keys and positive introspection answers.
/// Issuer, audience, type and lifetime are checked before any call; nothing is ever fetched from an issuer that is not in <see cref="ResourceServerOptions.Issuers"/>. Tokens are never logged or kept:
/// the introspection cache is keyed by a SHA-256 of the token.
/// </summary>
public sealed class ResourceServerTokenValidator : IDisposable
{
    /// <summary>The longest a positive introspection answer is reused (never past the token's <c>exp</c>); negative answers are never reused.</summary>
    public static readonly TimeSpan PositiveAnswerLifetime = TimeSpan.FromSeconds(30);

    /// <summary>An unknown <c>kid</c> reads the issuer's keys again at most once in this time.</summary>
    public static readonly TimeSpan KeyRefreshInterval = TimeSpan.FromSeconds(30);

    private const string AccessTokenType = "at+jwt";
    private const int MaxDocumentBytes = 1024 * 1024;
    private const int MaxCachedAnswers = 10_000;

    private static readonly string[] Algorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
    ];

    private readonly ResourceServerOptions _options;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false };
    private readonly FrozenDictionary<string, IssuerKeys> _issuers;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _positive = new(StringComparer.Ordinal);

    /// <param name="options">The configuration; checked here, so a wrong one fails at start-up.</param>
    /// <param name="http">The client used for discovery, keys and introspection.</param>
    /// <param name="time">The clock; <see cref="TimeProvider.System"/> when null.</param>
    /// <exception cref="ArgumentException">An issuer is missing or not an absolute (https) address, the audience is empty, or introspection lacks the client's credentials.</exception>
    /// <exception cref="NotSupportedException"><see cref="RevocationCheck.SessionFeed"/>, which is not built.</exception>
    public ResourceServerTokenValidator(ResourceServerOptions options, HttpClient http, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        if (options.Issuers.Count == 0)
        {
            throw new ArgumentException("At least one issuer is needed.", nameof(options));
        }

        foreach (var issuer in options.Issuers)
        {
            if (!Uri.TryCreate(issuer, UriKind.Absolute, out var uri) || (options.RequireHttps && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new ArgumentException($"Issuer '{issuer}' is not an absolute https address without query or fragment.", nameof(options));
            }
        }

        if (string.IsNullOrWhiteSpace(options.Audience))
        {
            throw new ArgumentException("The audience (this API's resource identifier) is needed.", nameof(options));
        }

        switch (options.RevocationCheck)
        {
            case RevocationCheck.None:
                break;
            case RevocationCheck.Introspect when string.IsNullOrEmpty(options.ClientId) || string.IsNullOrEmpty(options.ClientSecret):
                throw new ArgumentException("Introspection needs the client id and secret of the resource's linked confidential client.", nameof(options));
            case RevocationCheck.Introspect:
                break;
            case RevocationCheck.SessionFeed:
                throw new NotSupportedException("RevocationCheck.SessionFeed is not available in this release; use Introspect for sensitive operations.");
            default:
                throw new ArgumentException("Unknown revocation check.", nameof(options));
        }

        if (options.ClockSkew < TimeSpan.Zero || options.IntrospectionTimeout <= TimeSpan.Zero || options.KeySetLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentException("Clock skew, introspection timeout and key set lifetime must be positive.", nameof(options));
        }

        _options = options;
        _http = http;
        _time = time ?? TimeProvider.System;
        _issuers = options.Issuers.Distinct(StringComparer.Ordinal).ToFrozenDictionary(i => i, i => new IssuerKeys(i), StringComparer.Ordinal);
    }

    /// <summary>The ordinary check: signature, issuer, audience, type and lifetime. No call to the issuer except to read its keys.</summary>
    public async Task<TokenCheckResult> ValidateAsync(string token, CancellationToken cancellationToken = default) =>
        (await CheckAsync(token, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>
    /// The check of a sensitive operation: the ordinary check, then <see cref="ResourceServerOptions.RevocationCheck"/>. With <see cref="RevocationCheck.Introspect"/> the issuer is asked whether the token
    /// is still active for this audience; a positive answer is reused at most <see cref="PositiveAnswerLifetime"/> and never past <c>exp</c>; any failure refuses (fail closed).
    /// </summary>
    public async Task<TokenCheckResult> ValidateSensitiveAsync(string token, CancellationToken cancellationToken = default)
    {
        var (result, jwt, issuer) = await CheckAsync(token, cancellationToken).ConfigureAwait(false);
        if (!result.IsValid || _options.RevocationCheck == RevocationCheck.None)
        {
            return result;
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var now = _time.GetUtcNow();
        if (_positive.TryGetValue(key, out var until))
        {
            if (now < until)
            {
                return result;
            }

            _positive.TryRemove(key, out _);
        }

        var (active, exp) = await IntrospectAsync(issuer!, token, cancellationToken).ConfigureAwait(false);
        if (active is not true)
        {
            return TokenCheckResult.Refused(active is null ? TokenCheckError.IntrospectionUnavailable : TokenCheckError.Inactive);
        }

        var keep = Min(now + PositiveAnswerLifetime, new DateTimeOffset(jwt!.ValidTo, TimeSpan.Zero));
        if (exp is { } answered)
        {
            keep = Min(keep, answered);
        }

        if (keep > now)
        {
            Remember(key, keep, now);
        }

        return result;
    }

    /// <summary>Releases the locks held per issuer.</summary>
    public void Dispose()
    {
        foreach (var issuer in _issuers.Values)
        {
            issuer.Dispose();
        }
    }

    private async Task<(TokenCheckResult Result, JsonWebToken? Token, IssuerKeys? Issuer)> CheckAsync(string token, CancellationToken cancellationToken)
    {
        JsonWebToken jwt;
        try
        {
            if (string.IsNullOrEmpty(token) || !_handler.CanReadToken(token))
            {
                return (TokenCheckResult.Refused(TokenCheckError.Malformed), null, null);
            }

            jwt = _handler.ReadJsonWebToken(token);
        }
        catch (ArgumentException)
        {
            return (TokenCheckResult.Refused(TokenCheckError.Malformed), null, null);
        }

        if (jwt.IsEncrypted)
        {
            return (TokenCheckResult.Refused(TokenCheckError.Malformed), null, null);
        }

        // Issuer and audience before any call, so a token of another organization or API never makes one (AS-OID-21).
        if (!jwt.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Iss, out var iss) || iss is null || !_issuers.TryGetValue(iss, out var issuer))
        {
            return (TokenCheckResult.Refused(TokenCheckError.UnknownIssuer), null, null);
        }

        if (!jwt.Audiences.Contains(_options.Audience, StringComparer.Ordinal))
        {
            return (TokenCheckResult.Refused(TokenCheckError.WrongAudience), null, null);
        }

        if (!string.Equals(jwt.Typ, AccessTokenType, StringComparison.OrdinalIgnoreCase) && !string.Equals(jwt.Typ, "application/" + AccessTokenType, StringComparison.OrdinalIgnoreCase))
        {
            return (TokenCheckResult.Refused(TokenCheckError.WrongType), null, null);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        if (!jwt.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Exp, out _) || now > jwt.ValidTo + _options.ClockSkew
            || (jwt.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Nbf, out _) && now + _options.ClockSkew < jwt.ValidFrom))
        {
            return (TokenCheckResult.Refused(TokenCheckError.Expired), null, null);
        }

        var keys = await issuer.KeysAsync(this, jwt.Kid, cancellationToken).ConfigureAwait(false);
        if (keys is null)
        {
            return (TokenCheckResult.Refused(TokenCheckError.KeysUnavailable), null, null);
        }

        var validated = await _handler.ValidateTokenAsync(jwt, Parameters(iss, keys)).ConfigureAwait(false);
        return validated.IsValid
            ? (TokenCheckResult.Valid(new ClaimsPrincipal(validated.ClaimsIdentity)), jwt, issuer)
            : (TokenCheckResult.Refused(TokenCheckError.InvalidSignature), null, null);
    }

    private TokenValidationParameters Parameters(string issuer, IReadOnlyList<SecurityKey> keys) => new()
    {
        ValidIssuer = issuer,
        ValidAudience = _options.Audience,
        IssuerSigningKeys = keys,
        ValidateIssuerSigningKey = true,
        ValidAlgorithms = Algorithms,
        ValidTypes = [AccessTokenType, "application/" + AccessTokenType],
        ValidateLifetime = false, // checked above against the injected clock
        RequireSignedTokens = true,
        TryAllIssuerSigningKeys = false,
        NameClaimType = JwtRegisteredClaimNames.Sub,
        RoleClaimType = "role",
    };

    private async Task<(bool? Active, DateTimeOffset? Exp)> IntrospectAsync(IssuerKeys issuer, string token, CancellationToken cancellationToken)
    {
        var endpoint = await issuer.IntrospectionEndpointAsync(this, cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return (null, null);
        }

        using var timeout = new CancellationTokenSource(_options.IntrospectionTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new FormUrlEncodedContent([new("token", token), new("token_type_hint", "access_token")]),
            };

            // RFC 6749 section 2.3.1: client id and secret form-encoded, then Basic.
            var credentials = Encoding.UTF8.GetBytes(FormEncode(_options.ClientId!) + ":" + FormEncode(_options.ClientSecret!));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(credentials));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return (null, null); // 429, 5xx, a refused client: unreachable for this purpose, so refused
            }

            using var answer = await ReadJsonAsync(response, linked.Token).ConfigureAwait(false);
            if (answer is null || answer.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var root = answer.RootElement;
            if (!root.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.True)
            {
                return (false, null);
            }

            if (!AudienceOf(root).Contains(_options.Audience, StringComparer.Ordinal)
                || (root.TryGetProperty("iss", out var iss) && iss.ValueKind == JsonValueKind.String && !string.Equals(iss.GetString(), issuer.Issuer, StringComparison.Ordinal)))
            {
                return (false, null);
            }

            DateTimeOffset? exp = root.TryGetProperty("exp", out var e) && e.TryGetInt64(out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
            return (true, exp);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, null); // timed out
        }
        catch (HttpRequestException)
        {
            return (null, null);
        }
    }

    private void Remember(string key, DateTimeOffset until, DateTimeOffset now)
    {
        if (_positive.Count >= MaxCachedAnswers)
        {
            foreach (var entry in _positive)
            {
                if (entry.Value <= now)
                {
                    _positive.TryRemove(entry.Key, out _);
                }
            }

            if (_positive.Count >= MaxCachedAnswers)
            {
                _positive.Clear(); // costs only extra introspection calls
            }
        }

        _positive[key] = until;
    }

    private static List<string> AudienceOf(JsonElement root) =>
        !root.TryGetProperty("aud", out var aud) ? []
        : aud.ValueKind == JsonValueKind.String ? [aud.GetString()!]
        : aud.ValueKind == JsonValueKind.Array ? [.. aud.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!)]
        : [];

    private static string FormEncode(string value) => Uri.EscapeDataString(value).Replace("%20", "+", StringComparison.Ordinal);

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static async Task<JsonDocument?> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxDocumentBytes)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxDocumentBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            return JsonDocument.Parse(buffer.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>One allowed issuer: its discovery document and signing keys, read lazily and again after <see cref="ResourceServerOptions.KeySetLifetime"/> or an unknown <c>kid</c>.</summary>
    private sealed class IssuerKeys(string issuer) : IDisposable
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private IReadOnlyList<SecurityKey>? _keys;
        private Uri? _introspection;
        private DateTimeOffset _readAt = DateTimeOffset.MinValue;
        private DateTimeOffset _missReadAt = DateTimeOffset.MinValue;

        public string Issuer { get; } = issuer;

        public void Dispose() => _lock.Dispose();

        public async Task<IReadOnlyList<SecurityKey>?> KeysAsync(ResourceServerTokenValidator owner, string? kid, CancellationToken cancellationToken)
        {
            var now = owner._time.GetUtcNow();
            if (_keys is { } keys && !NeedsRead(owner, keys, kid, now))
            {
                return keys;
            }

            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                now = owner._time.GetUtcNow();
                if (_keys is null || NeedsRead(owner, _keys, kid, now))
                {
                    if (_keys is not null && now - _readAt < owner._options.KeySetLifetime)
                    {
                        _missReadAt = now; // a read for an unknown kid: at most one per interval
                    }

                    await ReadAsync(owner, cancellationToken).ConfigureAwait(false);
                }

                return _keys;
            }
            finally
            {
                _lock.Release();
            }
        }

        private bool NeedsRead(ResourceServerTokenValidator owner, IReadOnlyList<SecurityKey> keys, string? kid, DateTimeOffset now) =>
            now - _readAt >= owner._options.KeySetLifetime
            || (kid is not null && !keys.Any(k => k.KeyId == kid) && now - _missReadAt >= KeyRefreshInterval);

        public async Task<Uri?> IntrospectionEndpointAsync(ResourceServerTokenValidator owner, CancellationToken cancellationToken)
        {
            if (_introspection is null)
            {
                await KeysAsync(owner, null, cancellationToken).ConfigureAwait(false);
            }

            return _introspection;
        }

        /// <summary>Reads discovery and keys. On failure the keys already held are kept (a fetch failure is not a revocation); with none, the token is refused.</summary>
        private async Task ReadAsync(ResourceServerTokenValidator owner, CancellationToken cancellationToken)
        {
            var now = owner._time.GetUtcNow();
            try
            {
                using var discovery = await GetJsonAsync(owner, new Uri(Issuer.TrimEnd('/') + "/.well-known/openid-configuration"), cancellationToken).ConfigureAwait(false);
                if (discovery is null || !discovery.RootElement.TryGetProperty("issuer", out var announced) || announced.GetString() != Issuer
                    || !TryAddress(owner, discovery.RootElement, "jwks_uri", out var jwksUri))
                {
                    _readAt = now; // do not read again on every request
                    return;
                }

                using var jwks = await GetJsonAsync(owner, jwksUri!, cancellationToken).ConfigureAwait(false);
                if (jwks is null)
                {
                    _readAt = now;
                    return;
                }

                var keys = new JsonWebKeySet(jwks.RootElement.GetRawText()).GetSigningKeys();
                _keys = [.. keys];
                _introspection = TryAddress(owner, discovery.RootElement, "introspection_endpoint", out var introspection) ? introspection : null;
                _readAt = now;
            }
            catch (Exception e) when ((e is HttpRequestException or ArgumentException or InvalidOperationException or JsonException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
            {
                _readAt = now;
            }
        }

        private static bool TryAddress(ResourceServerTokenValidator owner, JsonElement document, string name, out Uri? address)
        {
            address = document.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri)
                && (!owner._options.RequireHttps || uri.Scheme == Uri.UriSchemeHttps) ? uri : null;
            return address is not null;
        }

        private static async Task<JsonDocument?> GetJsonAsync(ResourceServerTokenValidator owner, Uri address, CancellationToken cancellationToken)
        {
            using var response = await owner._http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK ? await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false) : null;
        }
    }
}
