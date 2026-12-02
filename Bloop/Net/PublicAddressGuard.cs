using System.Net;
using System.Net.Sockets;

namespace Bloop.Net;

// Decides whether an address is globally routable. Used before a server fetches an
// address supplied by a user, so that such requests can never reach the server's own
// network.
public static class PublicAddressGuard
{
    private static readonly (IPAddress Network, int PrefixLength)[] BlockedV4 =
    [
        (IPAddress.Parse("0.0.0.0"), 8),
        (IPAddress.Parse("10.0.0.0"), 8),
        (IPAddress.Parse("100.64.0.0"), 10),
        (IPAddress.Parse("127.0.0.0"), 8),
        (IPAddress.Parse("169.254.0.0"), 16),
        (IPAddress.Parse("172.16.0.0"), 12),
        (IPAddress.Parse("192.0.0.0"), 24),
        (IPAddress.Parse("192.0.2.0"), 24),
        (IPAddress.Parse("192.88.99.0"), 24),
        (IPAddress.Parse("192.168.0.0"), 16),
        (IPAddress.Parse("198.18.0.0"), 15),
        (IPAddress.Parse("198.51.100.0"), 24),
        (IPAddress.Parse("203.0.113.0"), 24),
        (IPAddress.Parse("224.0.0.0"), 3),
    ];

    // Global unicast IPv6 is 2000::/3. Everything outside it is local, mapped or reserved.
    private static readonly (IPAddress Network, int PrefixLength) GlobalUnicastV6 = (IPAddress.Parse("2000::"), 3);

    // Ranges inside 2000::/3 that tunnel to, or stand in for, other addresses: IETF
    // protocol assignments including Teredo, documentation, and 6to4, which embeds an
    // arbitrary IPv4 address.
    private static readonly (IPAddress Network, int PrefixLength)[] BlockedV6 =
    [
        (IPAddress.Parse("2001::"), 23),
        (IPAddress.Parse("2001:db8::"), 32),
        (IPAddress.Parse("2002::"), 16),
        (IPAddress.Parse("3fff::"), 20),
    ];

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => !BlockedV4.Any(range => IsInRange(address, range)),
            AddressFamily.InterNetworkV6 =>
                IsInRange(address, GlobalUnicastV6) && !BlockedV6.Any(range => IsInRange(address, range)),
            _ => false,
        };
    }

    private static bool IsInRange(IPAddress address, (IPAddress Network, int PrefixLength) range)
    {
        var addressBytes = address.GetAddressBytes();
        var networkBytes = range.Network.GetAddressBytes();

        var fullBytes = range.PrefixLength / 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (addressBytes[i] != networkBytes[i])
                return false;
        }

        var remainingBits = range.PrefixLength % 8;
        if (remainingBits == 0)
            return true;

        var mask = (byte)(0xFF << (8 - remainingBits));
        return (addressBytes[fullBytes] & mask) == (networkBytes[fullBytes] & mask);
    }
}
