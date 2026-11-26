using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = System.Net.IPNetwork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Synvro.BuildingBlocks.Infrastructure.Http;

/// <summary>
/// The IP address of the client whose request is being served, for the audit trail (FR-AUD-001). It follows the request's asynchronous flow, also into work the request starts and answers
/// before (registration), and is null where there is no client (the Worker, provisioning). It is personal data: not logged, and kept only where it can be erased (<c>AuditOutbox</c>).
/// </summary>
public static class ClientAddress
{
    private static readonly AsyncLocal<IPAddress?> Value = new();

    public static IPAddress? Current => Value.Value;

    /// <summary>Makes <paramref name="address"/> the client for the code up to disposal, in its one spelling: IPv4 as IPv4, no IPv6 zone.</summary>
    public static IDisposable Use(IPAddress? address)
    {
        var previous = Value.Value;
        Value.Value = address switch
        {
            null => null,
            { IsIPv4MappedToIPv6: true } => address.MapToIPv4(),
            { AddressFamily: AddressFamily.InterNetworkV6 } => new IPAddress(address.GetAddressBytes()),
            _ => address,
        };
        return new Restore(previous);
    }

    private sealed class Restore(IPAddress? previous) : IDisposable
    {
        public void Dispose() => Value.Value = previous;
    }
}

internal static class TrustedProxies
{
    public const string Key = "Network:TrustedProxies";

    /// <summary>
    /// Takes the client address from <c>X-Forwarded-For</c> only when the peer is in a listed network (CIDR). Nothing is listed by default, so no header is believed. The host name and scheme are
    /// never taken from a header here: the organization follows the request's own host. A value that is not a bounded network stops the host.
    /// </summary>
    public static void Use(IApplicationBuilder app)
    {
        var section = app.ApplicationServices.GetService<IConfiguration>()?.GetSection(Key);
        if (section is null)
        {
            return;
        }

        if (section.Value is { } single)
        {
            throw new InvalidOperationException($"{Key} is a list (for example {Key}:0), not the single value '{single}'.");
        }

        var networks = section.GetChildren().Select(c => Parse(c.Value)).ToList();
        if (networks.Count == 0)
        {
            return; // the framework would trust every peer if it ran with empty lists
        }

        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = null }; // as many hops as are themselves trusted
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear(); // the defaults trust loopback
        foreach (var network in networks)
        {
            options.KnownIPNetworks.Add(network);
        }

        app.UseForwardedHeaders(options);
    }

    private static IPNetwork Parse(string? value) =>
        value is not null && value.Contains('/', StringComparison.Ordinal) && IPNetwork.TryParse(value, out var network) && network.PrefixLength > 0
            ? network
            : throw new InvalidOperationException($"{Key}: '{value}' is not a network in CIDR form such as 10.1.2.3/32. A network of every address is not allowed.");
}
