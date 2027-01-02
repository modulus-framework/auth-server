using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Applications.Domain;

/// <summary>A public key a client signs its authentication assertions with (<c>private_key_jwt</c>, FR-APP-002). <c>Jwk</c> holds public members only.</summary>
public sealed record ClientKey(Guid Id, string Jwk, CredentialState State, DateTimeOffset? ExpiresAt, DateTimeOffset CreatedAt)
{
    public bool IsUsableAt(DateTimeOffset now) =>
        State is CredentialState.Active or CredentialState.Expiring && (ExpiresAt is null || ExpiresAt > now);
}

/// <summary>What may be registered as a client key (spec 008 section 9): an RSA key of 2048 to 8192 bits (RS256, PS256) or a P-256 key (ES256), public members only.</summary>
public static class ClientKeyRules
{
    private const int MaxLength = 4096;

    private static readonly string[] PrivateMembers = ["d", "p", "q", "dp", "dq", "qi", "oth", "k"];

    /// <summary>The key as it is stored: rebuilt from the accepted members, so nothing else that was sent is kept.</summary>
    public static Result<string> Normalize(string? jwk)
    {
        if (string.IsNullOrWhiteSpace(jwk) || jwk.Length > MaxLength)
        {
            return Invalid("Send one public key as a JSON Web Key.");
        }

        try
        {
            using var document = JsonDocument.Parse(jwk);
            var key = document.RootElement;
            if (key.ValueKind != JsonValueKind.Object)
            {
                return Invalid("Send one public key as a JSON Web Key.");
            }

            if (PrivateMembers.Any(name => key.TryGetProperty(name, out _)))
            {
                return Result.Failure<string>(Error.Validation("application.key_is_private", "This is a private or secret key. Send only the public key, and treat the one you sent as exposed."));
            }

            if (Text(key, "use") is { } use && use != "sig")
            {
                return Invalid("The key's use must be sig.");
            }

            var algorithm = Text(key, "alg");
            var kept = new JsonObject();
            switch (Text(key, "kty"))
            {
                case "RSA":
                    var modulus = Bytes(key, "n");
                    var exponent = Bytes(key, "e");
                    if (algorithm is not (null or "RS256" or "PS256") || modulus.Length is < 256 or > 1024 || modulus[0] == 0 || exponent.Length is < 1 or > 8)
                    {
                        return Invalid("An RSA key has 2048 to 8192 bits and signs with RS256 or PS256.");
                    }

                    using (var rsa = RSA.Create())
                    {
                        rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = exponent });
                    }

                    kept["kty"] = "RSA";
                    kept["n"] = Text(key, "n");
                    kept["e"] = Text(key, "e");
                    break;

                case "EC":
                    var x = Bytes(key, "x");
                    var y = Bytes(key, "y");
                    if (algorithm is not (null or "ES256") || Text(key, "crv") != "P-256" || x.Length != 32 || y.Length != 32)
                    {
                        return Invalid("An EC key is on the P-256 curve and signs with ES256.");
                    }

                    using (var ec = ECDsa.Create())
                    {
                        ec.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
                    }

                    kept["kty"] = "EC";
                    kept["crv"] = "P-256";
                    kept["x"] = Text(key, "x");
                    kept["y"] = Text(key, "y");
                    break;

                default:
                    return Invalid("The key type is RSA or EC.");
            }

            if (Text(key, "kid") is { } kid)
            {
                if (kid.Length is < 1 or > 128)
                {
                    return Invalid("A key id has 1 to 128 characters.");
                }

                kept["kid"] = kid;
            }

            if (algorithm is not null)
            {
                kept["alg"] = algorithm;
            }

            kept["use"] = "sig";
            return Result.Success(kept.ToJsonString());
        }
        catch (Exception e) when (e is JsonException or FormatException or CryptographicException or ArgumentException or InvalidOperationException)
        {
            return Invalid("The key could not be read.");
        }
    }

    private static string? Text(JsonElement key, string name) =>
        !key.TryGetProperty(name, out var value) ? null : value.ValueKind == JsonValueKind.String ? value.GetString() : throw new FormatException(name);

    private static byte[] Bytes(JsonElement key, string name) =>
        System.Buffers.Text.Base64Url.DecodeFromChars(Text(key, name) ?? throw new FormatException(name));

    private static Result<string> Invalid(string message) => Result.Failure<string>(Error.Validation("application.key_invalid", message));
}
