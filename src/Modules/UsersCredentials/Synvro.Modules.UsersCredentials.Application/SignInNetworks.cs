using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>What is remembered of where a sign-in came from: the hash of the address prefix, IPv4 /24 or IPv6 /48 (FR-SES-004).</summary>
public static class SignInNetworks
{
    public static byte[] Hash(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var bytes = plain.GetAddressBytes();
        var kept = plain.AddressFamily == AddressFamily.InterNetwork ? 3 : 6;
        return SHA256.HashData(Encoding.ASCII.GetBytes("net:" + Convert.ToHexString(bytes.AsSpan(0, kept))));
    }
}
