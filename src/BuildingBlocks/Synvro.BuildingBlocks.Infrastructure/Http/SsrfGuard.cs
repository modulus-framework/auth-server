using System.Net;
using System.Net.Sockets;

namespace Synvro.BuildingBlocks.Infrastructure.Http;

/// <summary>The resolved address of an outbound call is private, loopback or otherwise not routable on the public internet.</summary>
public sealed class SsrfBlockedException(string message) : Exception(message);

/// <summary>
/// Outbound connection guard (AB-16) for every call to an address an administrator typed: the name is resolved here and the connection goes to the checked address itself,
/// so a DNS answer cannot change between the check and the connect (rebinding). A handler that uses it must also refuse redirects and proxies.
/// </summary>
public static class SsrfGuard
{
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 ? IsPublicV6(address) : IsPublicV4(address.GetAddressBytes());
    }

    private static bool IsPublicV4(ReadOnlySpan<byte> b) => !(b[0] == 0
        || b[0] == 10
        || b[0] == 127
        || (b[0] == 172 && b[1] is >= 16 and <= 31)
        || (b[0] == 192 && b[1] == 168)
        || (b[0] == 169 && b[1] == 254)
        || (b[0] == 100 && b[1] is >= 64 and <= 127)
        || (b[0] == 192 && b[1] == 0 && b[2] == 0)
        || (b[0] == 198 && b[1] is 18 or 19)
        || (b[0] == 192 && b[1] == 0 && b[2] == 2) // the documentation ranges (RFC 5737), as 2001:db8::/32
        || (b[0] == 198 && b[1] == 51 && b[2] == 100)
        || (b[0] == 203 && b[1] == 0 && b[2] == 113)
        || b[0] >= 224);

    /// <summary>Only global unicast, without the ranges that carry another address inside them; NAT64 is judged by the IPv4 address it stands for.</summary>
    private static bool IsPublicV6(IPAddress address)
    {
        ReadOnlySpan<byte> b = address.GetAddressBytes();
        if (b[..12].SequenceEqual((ReadOnlySpan<byte>)[0x00, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0]))
        {
            return IsPublicV4(b[12..]);
        }

        var globalUnicast = (b[0] & 0xE0) == 0x20;
        var sixToFour = b[0] == 0x20 && b[1] == 0x02;
        var teredo = b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0;
        var documentation = b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8;
        return globalUnicast && !sixToFour && !teredo && !documentation;
    }

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, bool allowPrivate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        var allowed = addresses.Where(a => allowPrivate || IsPublic(a)).ToArray();
        if (allowed.Length == 0)
        {
            throw new SsrfBlockedException("The address is not allowed.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
