using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Synvro.Bff;

/// <summary>What a session keeps. It exists in clear only in memory while a request is handled.</summary>
internal sealed record BffSession(string AccessToken, string IdToken, string CsrfToken, string DisplayName);

/// <summary>A sign-in that has started: kept sealed in a short-lived cookie, which binds the callback to the browser that began it.</summary>
internal sealed record PendingSignIn(string State, string Verifier, string Nonce, string ReturnTo, DateTimeOffset ExpiresAt);

/// <summary>AES-256-GCM. The context is authenticated: a payload moved to another session, another organization or another use does not open.</summary>
internal static class Seal
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static byte[] Protect<T>(byte[] key, T value, byte[] context)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value);
        var result = new byte[NonceSize + TagSize + plain.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, NonceSize));
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(result.AsSpan(0, NonceSize), plain, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize), context);
        return result;
    }

    public static T? Open<T>(byte[] key, byte[] sealedValue, byte[] context)
        where T : class
    {
        if (sealedValue.Length < NonceSize + TagSize)
        {
            return null;
        }

        var plain = new byte[sealedValue.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(sealedValue.AsSpan(0, NonceSize), sealedValue.AsSpan(NonceSize + TagSize), sealedValue.AsSpan(NonceSize, TagSize), plain, context);
            return JsonSerializer.Deserialize<T>(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null; // another key, another context or damaged: the same as no session
        }
    }
}

internal static class BffRequest
{
    public const string CsrfHeader = "X-CSRF-Token";

    public static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? FromBase64Url(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        text = text.PadRight((text.Length + 3) / 4 * 4, '=');
        var buffer = new byte[text.Length];
        return Convert.TryFromBase64String(text, buffer, out var written) ? buffer[..written] : null;
    }

    public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    /// <summary>The profile's tag is part of what is authenticated, so a sealed session of one profile never opens as another's, whatever cookie it is presented in.</summary>
    public static byte[] SessionContext(BffProfile profile, Guid organizationId, byte[] idHash) => [.. Encoding.ASCII.GetBytes(profile.SessionTag), .. organizationId.ToByteArray(), .. idHash];

    public static byte[] SignInContext(BffProfile profile, Guid organizationId) => [.. Encoding.ASCII.GetBytes(profile.SignInTag), .. organizationId.ToByteArray()];

    public static bool Same(string? left, string right) =>
        left is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    /// <summary>False when the browser says the request comes from another site or origin. Absent headers are not proof of either, so state changes also need the antiforgery token.</summary>
    public static bool FromOwnOrigin(HttpRequest request, BffTenant tenant)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site is not ("" or "same-origin" or "none"))
        {
            return false;
        }

        var origin = request.Headers.Origin.ToString();
        return origin.Length == 0 || string.Equals(origin, tenant.OriginText, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Where to go after sign-in: a path inside the profile's own application only, so the sign-in can never be used to send a browser elsewhere.</summary>
    public static string SafeReturnTo(BffProfile profile, string? value) =>
        value is { Length: > 0 and <= 1024 } && value.StartsWith(profile.ReturnRoot, StringComparison.Ordinal)
        && !value.Contains('\\', StringComparison.Ordinal) && !value.Contains("..", StringComparison.Ordinal) && !value.Contains('%', StringComparison.Ordinal) && !value.Any(char.IsControl)
            ? value
            : profile.ReturnRoot;

    public static CookieOptions Cookie(TimeSpan lifetime, SameSiteMode sameSite) => new() { Secure = true, HttpOnly = true, Path = "/", SameSite = sameSite, MaxAge = lifetime, IsEssential = true };
}
