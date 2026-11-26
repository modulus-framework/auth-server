using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Infrastructure.Http;

namespace Synvro.Host.Web.Tests;

/// <summary>
/// Whose address a request has (FR-AUD-001; docs/operations/deployment.md section 3): the peer's, or what a proxy listed in <c>Network:TrustedProxies</c> forwarded. Nobody else's header is believed,
/// so a caller cannot choose the address that is audited or rate limited.
/// </summary>
public sealed class ClientAddressTests
{
    private static async Task<WebApplication> StartAsync(params string[] trusted)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(trusted.Select((value, i) => KeyValuePair.Create($"Network:TrustedProxies:{i}", (string?)value)));
        builder.Services.AddSynvroHttp();
        var app = builder.Build();
        app.UseSynvroHttp();
        app.Run(context => context.Response.WriteAsync($"{context.Connection.RemoteIpAddress}|{ClientAddress.Current}|{context.Request.Host}|{context.Request.Scheme}"));
        await app.StartAsync();
        return app;
    }

    private static async Task<string[]> SeenAsync(WebApplication app, string peer, string? forwardedFor)
    {
        var response = await app.GetTestServer().SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("acme.auth.localhost");
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            if (forwardedFor is not null)
            {
                context.Request.Headers["X-Forwarded-For"] = forwardedFor;
                context.Request.Headers["X-Forwarded-Host"] = "evil.example";
                context.Request.Headers["X-Forwarded-Proto"] = "https";
            }
        });
        using var reader = new StreamReader(response.Response.Body);
        return (await reader.ReadToEndAsync()).Split('|');
    }

    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [InlineData("", "10.0.0.1", "203.0.113.7", "10.0.0.1")] // nothing is trusted unless configured, not even loopback
    [InlineData("", "127.0.0.1", "203.0.113.7", "127.0.0.1")]
    [InlineData("10.0.0.0/8", "10.0.0.1", null, "10.0.0.1")]
    [InlineData("10.0.0.0/8", "10.0.0.1", "203.0.113.7", "203.0.113.7")]
    [InlineData("10.0.0.0/8", "::ffff:10.0.0.1", "203.0.113.7", "203.0.113.7")] // a dual-stack socket names an IPv4 proxy this way
    [InlineData("10.0.0.0/8", "198.51.100.9", "203.0.113.7", "198.51.100.9")] // not a proxy: its header is its own claim
    [InlineData("10.0.0.0/8", "127.0.0.1", "203.0.113.7", "127.0.0.1")]
    [InlineData("10.0.0.0/8", "10.0.0.1", "192.0.2.66, 203.0.113.7", "203.0.113.7")] // what the client sent ahead of the proxy's entry is ignored
    [InlineData("10.0.0.0/8", "10.0.0.1", "192.0.2.66, 203.0.113.7, 10.0.0.2", "203.0.113.7")] // two trusted proxies in a row
    [InlineData("10.0.0.0/8", "10.0.0.1", "not-an-address", "10.0.0.1")]
    public async Task Only_a_trusted_proxy_can_say_who_the_client_is(string trusted, string peer, string? forwardedFor, string expected)
    {
        await using var app = await StartAsync(trusted.Length == 0 ? [] : [trusted]);

        var seen = await SeenAsync(app, peer, forwardedFor);

        var address = IPAddress.Parse(seen[0]);
        Assert.Equal(expected, (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString()); // what rate limits see
        Assert.Equal(expected, seen[1]); // what the audit trail gets
        // Only the client address is taken from a proxy: the host picks the organization and must be the request's own.
        Assert.Equal(("acme.auth.localhost", "http"), (seen[2], seen[3]));
    }

    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    [InlineData("10.0.0.1")]
    [InlineData("10.0.0.0/33")]
    [InlineData("proxy.internal")]
    [InlineData("")]
    public async Task A_setting_that_is_not_a_bounded_network_stops_the_host(string value)
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(value));

        Assert.Contains("Network:TrustedProxies", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public async Task No_address_is_left_over_after_a_request()
    {
        await using var app = await StartAsync();

        await SeenAsync(app, "203.0.113.7", null);

        Assert.Null(ClientAddress.Current);
    }
}
