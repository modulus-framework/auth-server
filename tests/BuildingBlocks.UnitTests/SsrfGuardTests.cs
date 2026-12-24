using System.Net;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Xunit;

namespace Synvro.BuildingBlocks.UnitTests;

/// <summary>AB-16: which addresses an outbound call may reach.</summary>
[Trait("FR", "FR-FED-005")]
[Trait("AS", "AS-FED-07")]
public sealed class SsrfGuardTests
{
    [Theory]
    [InlineData("93.184.216.34")]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946")]
    [InlineData("64:ff9b::5db8:d822")] // NAT64 of a public address
    public void Public_addresses_are_allowed(string address) => Assert.True(SsrfGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("192.0.2.1")] // the three documentation ranges, as 2001:db8::/32 below
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("ff02::1")]
    [InlineData("::10.0.0.1")] // IPv4-compatible
    [InlineData("64:ff9b::a9fe:a9fe")] // NAT64 of the cloud metadata address
    [InlineData("64:ff9b:1::a00:1")] // local-use NAT64
    [InlineData("2002:0a00:0001::1")] // 6to4 of 10.0.0.1
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2")] // Teredo
    [InlineData("2001:db8::1")]
    public void Addresses_inside_a_network_are_refused(string address) => Assert.False(SsrfGuard.IsPublic(IPAddress.Parse(address)));
}
