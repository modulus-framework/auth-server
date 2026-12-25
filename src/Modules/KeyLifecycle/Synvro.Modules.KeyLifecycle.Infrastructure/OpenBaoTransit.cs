using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Contracts;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>Settings of the OpenBao connection: either a token, or an AppRole (<c>RoleId</c> and <c>SecretId</c>), never both. Token and secret id are secrets: read from configuration or the environment, never logged.</summary>
public sealed class OpenBaoOptions
{
    public const string Section = "OpenBao";

    public string Address { get; set; } = string.Empty;

    public string Token { get; set; } = string.Empty;

    /// <summary>AppRole sign-in, the production way: one role per service, each with its own policy (<c>deploy/openbao/policies</c>).</summary>
    public string RoleId { get; set; } = string.Empty;

    public string SecretId { get; set; } = string.Empty;

    public string AppRoleMount { get; set; } = "approle";

    /// <summary>Stops a host whose connection settings are incomplete or ambiguous: with both a token and an AppRole, one would silently win.</summary>
    public void Validate()
    {
        var token = !string.IsNullOrWhiteSpace(Token);
        var role = !string.IsNullOrWhiteSpace(RoleId);
        var secret = !string.IsNullOrWhiteSpace(SecretId);
        if (string.IsNullOrWhiteSpace(Address))
        {
            throw new InvalidOperationException("Setting 'OpenBao:Address' is required.");
        }

        if (token && (role || secret))
        {
            throw new InvalidOperationException("Set either 'OpenBao:Token' or 'OpenBao:RoleId' with 'OpenBao:SecretId', not both.");
        }

        if (!token && !(role && secret))
        {
            throw new InvalidOperationException("Settings 'OpenBao:RoleId' and 'OpenBao:SecretId' are required (or 'OpenBao:Token').");
        }
    }

    public string TransitMount { get; set; } = "transit";

    /// <summary>The KV version 2 mount that holds program secrets (<see cref="OpenBaoKvVault"/>). OpenBao dev mode mounts <c>secret</c> already; production mounts it with the operator's policy.</summary>
    public string KvMount { get; set; } = "secret";

    /// <summary>The client timeout; an outage fails issuance after this long (spike S2 E5 used 2 s).</summary>
    public int TimeoutSeconds { get; set; } = 2;

    /// <summary>Development only: mounts the Transit engine when it is missing. Production mounts it with the operator's policy.</summary>
    public bool EnsureMount { get; set; }
}

/// <summary>
/// ADR-006: keys live in OpenBao Transit, one key per <c>kid</c>, non-exportable. ES256 is <c>ecdsa-p256</c> with <c>marshaling_algorithm=jws</c> (raw R||S). Plain HTTP, no client library.
/// Signing is one synchronous call per token (the JWT stack is synchronous); any failure surfaces as <see cref="KeysUnavailableException"/>, never as a weaker signature.
/// </summary>
public sealed class OpenBaoTransit(HttpClient http, OpenBaoOptions options, OpenBaoTokenSource? tokenSource = null) : IKeyBackend
{
    private readonly OpenBaoTokenSource _tokens = tokenSource ?? new OpenBaoTokenSource(() => throw new InvalidOperationException("AppRole needs a token source."), options, TimeProvider.System);

    public async Task<string> CreateSigningKeyAsync(string vaultRef, string kid, string algorithm, CancellationToken cancellationToken)
    {
        var type = algorithm switch
        {
            SigningAlgorithms.Es256 => "ecdsa-p256",
            SigningAlgorithms.Rs256 => "rsa-2048",
            _ => throw new NotSupportedException("Only ES256 and RS256 are built."),
        };

        try
        {
            if (options.EnsureMount)
            {
                using var mount = Request(HttpMethod.Post, "sys/mounts/" + options.TransitMount, new JsonObject { ["type"] = "transit" });
                using var mounted = await http.SendAsync(mount, cancellationToken);
                // 400 "path is already in use" is the normal answer on every run after the first.
            }

            using var create = Request(HttpMethod.Post, $"{options.TransitMount}/keys/{vaultRef}", new JsonObject { ["type"] = type, ["exportable"] = false, ["allow_plaintext_backup"] = false });
            Ensure(create, await http.SendAsync(create, cancellationToken));
            using var read = Request(HttpMethod.Get, $"{options.TransitMount}/keys/{vaultRef}", null);
            using var response = await http.SendAsync(read, cancellationToken);
            Ensure(read, response);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
            var pem = body["data"]!["keys"]!["1"]!["public_key"]!.GetValue<string>();
            if (algorithm == SigningAlgorithms.Rs256)
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(pem);
                var parameters = rsa.ExportParameters(false);
                return new JsonObject
                {
                    ["kty"] = "RSA",
                    ["n"] = B64(parameters.Modulus!),
                    ["e"] = B64(parameters.Exponent!),
                    ["kid"] = kid,
                    ["use"] = "sig",
                    ["alg"] = SigningAlgorithms.Rs256,
                }.ToJsonString();
            }

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(pem);
            var p = ecdsa.ExportParameters(false);
            return new JsonObject
            {
                ["kty"] = "EC",
                ["crv"] = "P-256",
                ["x"] = B64(p.Q.X!),
                ["y"] = B64(p.Q.Y!),
                ["kid"] = kid,
                ["use"] = "sig",
                ["alg"] = "ES256",
            }.ToJsonString();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or CryptographicException)
        {
            throw new KeysUnavailableException("OpenBao could not create the key.", ex);
        }
    }

    public async Task<string> CreateWrappedDataKeyAsync(string vaultRef, CancellationToken cancellationToken)
    {
        try
        {
            if (options.EnsureMount)
            {
                using var mount = Request(HttpMethod.Post, "sys/mounts/" + options.TransitMount, new JsonObject { ["type"] = "transit" });
                using var mounted = await http.SendAsync(mount, cancellationToken);
            }

            // The wrapping key never leaves OpenBao; only the data key it wraps is ever in this process, and only unwrapped on demand.
            using var create = Request(HttpMethod.Post, $"{options.TransitMount}/keys/{vaultRef}", new JsonObject { ["type"] = "aes256-gcm96", ["exportable"] = false, ["allow_plaintext_backup"] = false });
            Ensure(create, await http.SendAsync(create, cancellationToken));
            using var datakey = Request(HttpMethod.Post, $"{options.TransitMount}/datakey/wrapped/{vaultRef}", new JsonObject { ["bits"] = 256 });
            using var response = await http.SendAsync(datakey, cancellationToken);
            Ensure(datakey, response);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
            return body["data"]!["ciphertext"]!.GetValue<string>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NullReferenceException)
        {
            throw new KeysUnavailableException("OpenBao could not create the data key.", ex);
        }
    }

    public byte[] Unwrap(string vaultRef, string wrappedKey)
    {
        try
        {
            using var request = Request(HttpMethod.Post, $"{options.TransitMount}/decrypt/{vaultRef}", new JsonObject { ["ciphertext"] = wrappedKey });
            using var response = http.Send(request);
            Ensure(request, response);
            using var stream = response.Content.ReadAsStream();
            var key = Convert.FromBase64String(JsonNode.Parse(stream)!["data"]!["plaintext"]!.GetValue<string>());
            return key.Length == 32 ? key : throw new KeysUnavailableException("OpenBao returned an unexpected data key.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException or NullReferenceException or InvalidOperationException)
        {
            throw new KeysUnavailableException("OpenBao could not unwrap the data key.", ex);
        }
    }

    public byte[] Sign(string vaultRef, string algorithm, ReadOnlySpan<byte> input)
    {
        try
        {
            var rs256 = algorithm == SigningAlgorithms.Rs256;
            var body = new JsonObject
            {
                ["input"] = Convert.ToBase64String(input),
                ["hash_algorithm"] = "sha2-256",
            };
            // ECDSA: raw R||S as JWS wants it. RSA: PKCS#1 v1.5 is RS256; OpenBao would use PSS by default.
            body[rs256 ? "signature_algorithm" : "marshaling_algorithm"] = rs256 ? "pkcs1v15" : "jws";
            using var request = Request(HttpMethod.Post, $"{options.TransitMount}/sign/{vaultRef}", body);
            using var response = http.Send(request);
            Ensure(request, response);
            using var stream = response.Content.ReadAsStream();
            var signature = JsonNode.Parse(stream)!["data"]!["signature"]!.GetValue<string>();
            var encoded = signature[(signature.LastIndexOf(':') + 1)..].Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
            var raw = Convert.FromBase64String(encoded);
            return raw.Length == (rs256 ? 256 : 64) ? raw : throw new KeysUnavailableException("OpenBao returned an unexpected signature.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException or NullReferenceException or InvalidOperationException)
        {
            throw new KeysUnavailableException("OpenBao could not sign.", ex);
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, JsonObject? body)
    {
        var request = new HttpRequestMessage(method, "v1/" + path);
        request.Headers.Add("X-Vault-Token", _tokens.GetToken());
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private void Ensure(HttpRequestMessage request, HttpResponseMessage response)
    {
        _tokens.Refused(response.StatusCode, request.Headers.GetValues("X-Vault-Token").First());
        response.EnsureSuccessStatusCode();
    }

    private static string B64(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
