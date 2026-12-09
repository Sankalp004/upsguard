using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace UPSGuard.Core.Probe;

/// <summary>
/// Resolves the DHCP/DNS name of a LAN device. Windows' default resolver often
/// points at a different adapter (a phone hotspot, a VPN), so for local
/// addresses the PTR query is sent straight to the DNS server of the interface
/// that owns the subnet - normally the router, which knows every DHCP client's
/// name. Results are cached: a miss is retried after half a minute so a device
/// that just came back gets its name without hammering the router.
/// </summary>
public static class LanNameResolver
{
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan HitTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MissTtl = TimeSpan.FromSeconds(30);

    private readonly record struct CacheEntry(string? Name, DateTimeOffset At);

    public static async Task<string?> ResolveAsync(string host, CancellationToken token = default)
    {
        var key = (host ?? "").Trim();
        if (key.Length == 0)
            return null;

        if (Cache.TryGetValue(key, out var cached))
        {
            var ttl = cached.Name is null ? MissTtl : HitTtl;
            if (DateTimeOffset.UtcNow - cached.At < ttl)
                return cached.Name;
        }

        string? name = null;
        try
        {
            if (!IPAddress.TryParse(key, out var address) ||
                address.AddressFamily != AddressFamily.InterNetwork)
            {
                name = await SystemResolveAsync(key, token).ConfigureAwait(false);
            }
            else
            {
                name = await SystemResolveAsync(key, token).ConfigureAwait(false);
                if (name is null)
                {
                    foreach (var server in NameServersFor(address))
                    {
                        name = await QueryPtrAsync(server, address, token).ConfigureAwait(false);
                        if (name is not null)
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is SocketException or NetworkInformationException)
        {
        }

        name = Clean(name, key);
        Cache[key] = new CacheEntry(name, DateTimeOffset.UtcNow);
        return name;
    }

    private static string? Clean(string? name, string host)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0 || string.Equals(name, host, StringComparison.OrdinalIgnoreCase))
            return null;
        return name.Length > 64 ? name[..64] : name;
    }

    private static async Task<string?> SystemResolveAsync(string host, CancellationToken token)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(host)
                .WaitAsync(TimeSpan.FromSeconds(1.5), token)
                .ConfigureAwait(false);
            return entry.HostName;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException
                                       or OperationCanceledException or TimeoutException)
        {
            return null;
        }
    }

    // -- raw PTR query ------------------------------------------------------- #

    private static async Task<string?> QueryPtrAsync(
        IPAddress server, IPAddress address, CancellationToken token)
    {
        var octets = address.GetAddressBytes();
        var reverse = $"{octets[3]}.{octets[2]}.{octets[1]}.{octets[0]}.in-addr.arpa";
        var query = BuildQuery(reverse, out var id);
        if (query.Length == 0)
            return null;

        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            await udp.SendAsync(query, query.Length, new IPEndPoint(server, 53))
                .WaitAsync(TimeSpan.FromSeconds(1.5), token)
                .ConfigureAwait(false);
            var reply = await udp.ReceiveAsync()
                .WaitAsync(TimeSpan.FromSeconds(1.5), token)
                .ConfigureAwait(false);
            return ParsePtr(reply.Buffer, id);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException
                                       or TimeoutException)
        {
            return null;
        }
    }

    private static byte[] BuildQuery(string name, out ushort id)
    {
        id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        using var stream = new MemoryStream(64);

        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[..2], id);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..4], 0x0100); // recursion desired
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 1);      // one question
        stream.Write(header);

        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63)
                return Array.Empty<byte>();
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.WriteByte(0);

        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(tail[..2], 12); // PTR
        BinaryPrimitives.WriteUInt16BigEndian(tail[2..], 1);  // IN
        stream.Write(tail);
        return stream.ToArray();
    }

    private static string? ParsePtr(byte[] data, ushort id)
    {
        if (data.Length < 12)
            return null;
        if (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0)) != id)
            return null;
        var flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
        if ((flags & 0x000F) != 0) // rcode: NXDOMAIN, SERVFAIL, ...
            return null;

        var questions = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
        var answers = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        var offset = 12;

        for (var i = 0; i < questions; i++)
        {
            if (SkipName(data, ref offset) is null)
                return null;
            offset += 4;
            if (offset > data.Length)
                return null;
        }

        for (var i = 0; i < answers; i++)
        {
            if (SkipName(data, ref offset) is null)
                return null;
            if (offset + 10 > data.Length)
                return null;
            var type = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 8));
            offset += 10;
            if (offset + length > data.Length)
                return null;
            if (type == 12)
                return ReadName(data, offset, out _);
            offset += length;
        }
        return null;
    }

    private static string? SkipName(byte[] data, ref int offset)
    {
        var name = ReadName(data, offset, out var next);
        if (name is null)
            return null;
        offset = next;
        return name;
    }

    private static string? ReadName(byte[] data, int offset, out int next)
    {
        var labels = new List<string>();
        var jumped = false;
        next = offset;
        var guard = 0;

        while (offset >= 0 && offset < data.Length && guard++ < 128)
        {
            var length = data[offset];
            if (length == 0)
            {
                offset++;
                if (!jumped)
                    next = offset;
                return labels.Count == 0 ? null : string.Join(".", labels);
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (offset + 1 >= data.Length)
                    return null;
                var pointer = ((length & 0x3F) << 8) | data[offset + 1];
                if (!jumped)
                {
                    next = offset + 2;
                    jumped = true;
                }
                if (pointer >= offset) // only backwards: keeps loops impossible
                    return null;
                offset = pointer;
                continue;
            }

            if (offset + 1 + length > data.Length || length > 63)
                return null;
            labels.Add(Encoding.ASCII.GetString(data, offset + 1, length));
            offset += 1 + length;
        }
        return null;
    }

    // -- which DNS server knows this subnet? -------------------------------- #

    private static IEnumerable<IPAddress> NameServersFor(IPAddress target)
    {
        var servers = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or
                        NetworkInterfaceType.Tunnel)
                    continue;

                var props = nic.GetIPProperties();
                var locals = props.UnicastAddresses
                    .Where(unicast => unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    .ToList();
                if (locals.Count == 0)
                    continue;
                if (!locals.Any(unicast => SameSubnet(
                        unicast.Address, unicast.PrefixLength, target)))
                    continue;

                foreach (var dns in props.DnsAddresses)
                {
                    if (dns.AddressFamily == AddressFamily.InterNetwork &&
                        !dns.Equals(IPAddress.Any) && !dns.Equals(IPAddress.Loopback))
                        servers.Add(dns);
                }
                foreach (var gateway in props.GatewayAddresses)
                {
                    if (gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !gateway.Address.Equals(IPAddress.Any))
                        servers.Add(gateway.Address);
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        return servers.Distinct();
    }

    private static bool SameSubnet(IPAddress local, int prefixLength, IPAddress other)
    {
        if (prefixLength is < 0 or > 32)
            return false;
        var a = local.GetAddressBytes();
        var b = other.GetAddressBytes();
        var fullBytes = prefixLength / 8;
        var bits = prefixLength % 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        if (bits == 0)
            return true;
        var mask = (byte)(0xFF << (8 - bits));
        return (a[fullBytes] & mask) == (b[fullBytes] & mask);
    }
}
