using System.Net;
using System.Net.Sockets;

namespace WebApi.Forwarding;

public sealed class TrustedForwardingOptions
{
    public bool Enabled { get; init; }
    public int ForwardLimit { get; init; } = 1;
    public string[] KnownProxies { get; init; } = [];
    public string[] KnownIPNetworks { get; init; } = [];

    internal bool IsValid() =>
        ForwardLimit > 0 && KnownProxies is not null && KnownIPNetworks is not null &&
        (!Enabled || KnownProxies.Length > 0 || KnownIPNetworks.Length > 0) &&
        KnownProxies.All(value => IPAddress.TryParse(value, out var ip) &&
            IsExplicitAddress(value, ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)) &&
        KnownIPNetworks.All(value => IPNetwork.TryParse(value, out var network) &&
            network.PrefixLength > 0 && IsExplicitAddress(value.Split('/')[0], network.BaseAddress));

    // Require ordinary dotted decimals for IPv4, including proxies reached via dual-mode sockets.
    private static bool IsExplicitAddress(string value, IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetwork ? ip.ToString() == value : !ip.IsIPv4MappedToIPv6;
}
