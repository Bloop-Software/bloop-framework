using System.Net;
using System.Net.Sockets;

namespace Bloop.Net;

// An HTTP handler for fetching addresses supplied by users. It resolves each host itself
// and connects only to globally routable addresses, which also defeats a DNS record that
// changes between a check and the connection. Redirects are left to the caller so each
// hop can be validated, and no proxy is used because a proxy would hide the real target
// from the address check. Cookies are neither kept nor sent: one handler serves every
// caller, so a cookie set in answer to one user's address would otherwise travel with
// the next user's request to the same host.
public static class PublicInternetHttpHandler
{
    public const string BlockedMessage = "The address is not reachable from the internet";

    public static SocketsHttpHandler Create(TimeSpan? connectTimeout = null) =>
        new()
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectAsync,
        };

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        }
        catch (SocketException)
        {
            // Reported exactly like a blocked address, so the outcome cannot be used to
            // discover which internal names exist.
            throw new HttpRequestException(BlockedMessage);
        }

        if (addresses.Length == 0 || addresses.Any(address => !PublicAddressGuard.IsPublic(address)))
            throw new HttpRequestException(BlockedMessage);

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
