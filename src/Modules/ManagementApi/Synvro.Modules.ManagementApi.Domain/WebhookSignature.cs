using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Synvro.Modules.ManagementApi.Domain;

/// <summary>
/// The signature of a webhook delivery (FR-API-005, AB-17): lower-case hex HMAC-SHA256, with the endpoint's secret, over the Unix time in seconds, a dot and the body as sent.
/// <see cref="Verify"/> is the sample verifier a receiver follows: it refuses a signature made more than <see cref="ReplayWindow"/> before or after its own clock.
/// </summary>
public static class WebhookSignature
{
    public static TimeSpan ReplayWindow { get; } = TimeSpan.FromMinutes(5);

    public static string Sign(ReadOnlySpan<byte> secret, long timestamp, ReadOnlySpan<byte> body) => Convert.ToHexStringLower(Mac(secret, timestamp, body));

    public static bool Verify(ReadOnlySpan<byte> secret, long timestamp, ReadOnlySpan<byte> body, string signature, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var seconds = now.ToUnixTimeSeconds();
        var window = (long)ReplayWindow.TotalSeconds;
        if (timestamp < seconds - window || timestamp > seconds + window)
        {
            return false;
        }

        Span<byte> presented = stackalloc byte[HMACSHA256.HashSizeInBytes];
        return signature.Length == presented.Length * 2
            && Convert.FromHexString(signature, presented, out _, out _) == System.Buffers.OperationStatus.Done
            && CryptographicOperations.FixedTimeEquals(presented, Mac(secret, timestamp, body));
    }

    private static byte[] Mac(ReadOnlySpan<byte> secret, long timestamp, ReadOnlySpan<byte> body)
    {
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, secret);
        mac.AppendData(Encoding.ASCII.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture) + "."));
        mac.AppendData(body);
        return mac.GetHashAndReset();
    }
}
