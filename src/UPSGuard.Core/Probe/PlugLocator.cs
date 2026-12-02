using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace UPSGuard.Core.Probe;

/// <summary>
/// Follows a mains sensor by hardware address instead of IP. The user enters the
/// address once; UPSGuard reads the MAC and, if DHCP later moves the device, an
/// ARP sweep of the local /24 finds it again. This keeps a new lease from
/// looking like a power outage.
/// </summary>
public sealed class PlugLocator
{
    private readonly ProbeClient _probe;

    public PlugLocator(ProbeClient? probe = null) => _probe = probe ?? new ProbeClient();

    /// <summary>Read the MAC that currently answers at this address.</summary>
    public async Task<string?> LearnMacAsync(
        string host,
        IReadOnlyList<int> ports,
        double timeoutSeconds,
        bool pingEnabled,
        CancellationToken token = default)
    {
        var result = await _probe.ProbeHostAsync(host, ports, timeoutSeconds, pingEnabled,
            detailed: false, token: token).ConfigureAwait(false);
        return ProbeClient.NormaliseMac(result.Mac);
    }

    /// <summary>
    /// Find the current IPv4 address of the device with this MAC. The ARP cache is
    /// checked first; if the device is not there, a short ICMP sweep of the local
    /// /24(s) repopulates it. Ping is bounded, unlike a blind SendARP to 254 hosts.
    /// </summary>
    public async Task<string?> FindHostByMacAsync(string mac, CancellationToken token = default)
    {
        var wanted = ProbeClient.NormaliseMac(mac);
        if (wanted is null)
            return null;

        var cached = ArpCache().FirstOrDefault(entry => entry.Mac == wanted);
        if (cached.Address is not null)
            return cached.Address.ToString();

        var candidates = Candidates();
        if (candidates.Count == 0)
            return null;

        await PingSweepAsync(candidates, token).ConfigureAwait(false);

        var found = ArpCache().FirstOrDefault(entry => entry.Mac == wanted);
        return found.Address?.ToString();
    }

    private static List<IPAddress> Candidates()
    {
        var candidates = new List<IPAddress>();
        foreach (var local in ProbeClient.LocalIPv4Addresses())
        {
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
        IReadOnlyList<IPAddress> candidates, CancellationToken token)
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
                await ping.SendPingAsync(address, 250).WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PingException or SocketException
                                           or ArgumentException or OperationCanceledException)
            {
                // A missing host is normal during a sweep.
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    // -- ARP cache ----------------------------------------------------------- #

    private readonly record struct ArpEntry(IPAddress? Address, string Mac);

    private static IReadOnlyList<ArpEntry> ArpCache()
    {
        var size = 0;
        if (GetIpNetTable(IntPtr.Zero, ref size, false) != 0 && size <= 0)
            return Array.Empty<ArpEntry>();

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpNetTable(buffer, ref size, false) != 0)
                return Array.Empty<ArpEntry>();

            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<MibIpNetRow>();
            var rows = new List<ArpEntry>(Math.Max(0, count));
            for (var index = 0; index < count; index++)
            {
                var row = Marshal.PtrToStructure<MibIpNetRow>(
                    IntPtr.Add(buffer, 4 + index * rowSize));
                if (row.PhysicalAddressLength != 6)
                    continue;
                var mac = string.Join(":", row.PhysicalAddress
                    .Take(6)
                    .Select(value => value.ToString("x2")));
                rows.Add(new ArpEntry(
                    new IPAddress(BitConverter.GetBytes(row.Address)), mac));
            }
            return rows;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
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
