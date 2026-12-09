using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace UPSGuard.Core.Probe;

/// <summary>One device found on the local network, ready to show to the user.</summary>
public sealed record LanDevice(
    string Host,
    string? Mac,
    string? DnsName,
    IReadOnlyList<int> OpenPorts,
    string Identity,
    bool Reachable)
{
    /// <summary>What to show under the address: the DNS name when the router knows one.</summary>
    public string Describe()
    {
        var bits = new List<string>();
        if (!string.IsNullOrEmpty(DnsName))
            bits.Add(DnsName!);
        if (!string.IsNullOrEmpty(Mac))
            bits.Add(Mac!);
        if (OpenPorts.Count > 0)
            bits.Add("tcp " + string.Join(",", OpenPorts));
        if (Identity.Length > 0)
            bits.Add(Identity);
        return bits.Count == 0 ? "no answer" : string.Join(" · ", bits);
    }
}

/// <summary>
/// A small LAN radar: ping every address in the local /24(s), then read the ARP
/// cache and ask the web ports what the device is. The point is to let the user
/// pick the sensor that actually loses power with the mains, instead of typing
/// an IP and hoping it is the right plug.
/// </summary>
public static class LanScanner
{
    public static async Task<IReadOnlyList<LanDevice>> ScanAsync(
        IReadOnlyList<int> ports,
        double timeoutSeconds = 0.5,
        CancellationToken token = default)
    {
        var locals = ProbeClient.LocalIPv4Addresses();
        if (locals.Count == 0)
            return Array.Empty<LanDevice>();

        var candidates = Candidates(locals);
        var alive = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        await PingSweepAsync(candidates, alive, token).ConfigureAwait(false);

        var arp = ArpSnapshot();
        var interesting = candidates
            .Select(address => address.ToString())
            .Where(host => alive.ContainsKey(host) || arp.ContainsKey(host))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var probe = new ProbeClient();
        using var probeGate = new SemaphoreSlim(16);
        using var dnsGate = new SemaphoreSlim(8);
        var names = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);

        var results = await Task.WhenAll(interesting.Select(async host =>
        {
            var pingOk = alive.ContainsKey(host);
            arp.TryGetValue(host, out var mac);
            var openPorts = (IReadOnlyList<int>)Array.Empty<int>();
            var identity = "";
            var reachable = pingOk;

            try
            {
                await probeGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var result = await probe.ProbeHostAsync(
                        host, ports, Math.Max(0.35, timeoutSeconds), pingEnabled: false,
                        detailed: true, token: token).ConfigureAwait(false);
                    reachable |= result.Reachable;
                    openPorts = result.OpenPorts;
                    identity = result.Identity;
                    mac ??= result.Mac;
                }
                finally
                {
                    probeGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }

            await dnsGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                names[host] = await LanNameResolver.ResolveAsync(host, token)
                    .ConfigureAwait(false);
            }
            finally
            {
                dnsGate.Release();
            }

            return new LanDevice(
                host,
                ProbeClient.NormaliseMac(mac),
                names[host],
                openPorts,
                identity,
                reachable);
        })).ConfigureAwait(false);

        return results
            .Where(device => device.Reachable || device.Mac is not null)
            .OrderBy(device => SortKey(device.Host))
            .ToList();
    }

    private static List<IPAddress> Candidates(IReadOnlyList<IPAddress> locals)
    {
        var candidates = new List<IPAddress>();
        foreach (var local in locals)
        {
            // 100.64.0.0/10 is shared address space (Tailscale, CGNAT): not the
            // user's LAN, and sweeping it would ping strangers.
            var localBytes = local.GetAddressBytes();
            if (localBytes[0] == 100 && localBytes[1] is >= 64 and <= 127)
                continue;

            var bytes = local.GetAddressBytes();
            var prefix = (uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8;
            for (uint host = 1; host <= 254; host++)
            {
                var value = prefix | host;
                var address = new IPAddress(new[]
                {
                    (byte)(value >> 24), (byte)(value >> 16),
                    (byte)(value >> 8), (byte)value,
                });
                if (!address.Equals(local))
                    candidates.Add(address);
            }
        }
        return candidates;
    }

    private static async Task PingSweepAsync(
        IReadOnlyList<IPAddress> candidates,
        ConcurrentDictionary<string, byte> alive,
        CancellationToken token)
    {
        using var gate = new SemaphoreSlim(64);
        var tasks = candidates.Select(async address =>
        {
            try
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(address, 300)
                    .WaitAsync(token).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                    alive[address.ToString()] = 0;
            }
            catch (Exception ex) when (ex is PingException or SocketException
                                           or ArgumentException or OperationCanceledException)
            {
                // A silent address is the normal case during a sweep.
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static uint SortKey(string host) =>
        IPAddress.TryParse(host, out var address)
            ? (uint)address.GetAddressBytes()[0] << 24 |
              (uint)address.GetAddressBytes()[1] << 16 |
              (uint)address.GetAddressBytes()[2] << 8 |
              address.GetAddressBytes()[3]
            : uint.MaxValue;

    // -- ARP cache ----------------------------------------------------------- #

    private static Dictionary<string, string> ArpSnapshot()
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        var size = 0;
        if (GetIpNetTable(IntPtr.Zero, ref size, false) != 0 && size <= 0)
            return table;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpNetTable(buffer, ref size, false) != 0)
                return table;

            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<MibIpNetRow>();
            for (var index = 0; index < count; index++)
            {
                var row = Marshal.PtrToStructure<MibIpNetRow>(
                    IntPtr.Add(buffer, 4 + index * rowSize));
                // Type 2 is an invalid/stale entry: the address is not on the
                // wire any more, so listing it would show a phantom device.
                if (row.Type is not (3 or 4))
                    continue;
                if (row.PhysicalAddressLength != 6 || row.PhysicalAddress is null)
                    continue;
                var mac = string.Join(":", row.PhysicalAddress
                    .Take(6)
                    .Select(value => value.ToString("x2")));
                if (mac == "00:00:00:00:00:00")
                    continue;
                var address = new IPAddress(BitConverter.GetBytes(row.Address)).ToString();
                table[address] = mac;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return table;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpNetRow
    {
        public uint InterfaceIndex;
        public uint PhysicalAddressLength;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] PhysicalAddress;

        public uint Address;
        public uint Type;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpNetTable(IntPtr table, ref int size, bool order);
}
