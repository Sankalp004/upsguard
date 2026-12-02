using System.Net;
using System.Net.Sockets;

namespace UPSGuard.Core;

/// <summary>
/// Shared HttpClient factory. Prefers IPv4 addresses: on networks where IPv6
/// is advertised but not routable, .NET's default happy-eyeballs order makes
/// TLS to api.telegram.org fail while IPv4 works.
/// </summary>
public static class HttpFactory
{
    public static HttpClient Create(TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = ConnectPreferringIpv4Async,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };
        return new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(60),
        };
    }

    private static async ValueTask<Stream> ConnectPreferringIpv4Async(
        SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
            addresses = new[] { literal };
        else
            addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);

        var ordered = addresses
            .OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToList();

        Exception? last = null;
        foreach (var address in ordered)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                last = ex;
                socket.Dispose();
                if (token.IsCancellationRequested)
                    break;
            }
        }

        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }
}
