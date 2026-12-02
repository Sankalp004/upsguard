using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace UPSGuard.Core.Probe;

public sealed record ProbeResult
{
    public required string Host { get; init; }
    public bool Reachable { get; init; }
    public IReadOnlyList<int> OpenPorts { get; init; } = Array.Empty<int>();
    public bool PingOk { get; init; }
    public string? Mac { get; init; }
    public string Identity { get; init; } = "";
    public long ElapsedMs { get; init; }
    public string Note { get; init; } = "";

    public string Describe()
    {
        if (!Reachable)
            return Note.Length > 0 ? $"DOWN - {Note}" : "DOWN";
        var bits = new List<string>();
        if (OpenPorts.Count > 0)
            bits.Add("tcp " + string.Join(",", OpenPorts));
        if (PingOk)
            bits.Add("icmp");
        if (!string.IsNullOrEmpty(Mac))
            bits.Add($"mac {Mac}");
        if (Identity.Length > 0)
            bits.Add(Identity);
        return $"UP ({string.Join(", ", bits.DefaultIfEmpty("reachable"))})";
    }
}

public sealed class GroupResult
{
    public required IReadOnlyList<ProbeResult> Results { get; init; }
    public required IReadOnlyDictionary<string, string> Labels { get; init; }

    public bool Reachable => Results.Any(r => r.Reachable);
    public long ElapsedMs => Results.Count == 0 ? 0 : Results.Max(r => r.ElapsedMs);

    public string? LabelFor(ProbeResult result)
    {
        var mac = ProbeClient.NormaliseMac(result.Mac);
        if (mac is not null && Labels.TryGetValue(mac, out var byMac) && byMac.Length > 0)
            return byMac;
        if (Labels.TryGetValue(result.Host, out var byHost) && byHost.Length > 0)
            return byHost;
        return null;
    }

    public string NameFor(ProbeResult result) =>
        LabelFor(result) ?? (result.Host.Length > 0 ? result.Host : "plug");
}

/// <summary>
/// Reachability checks. A smart plug on the mains circuit drops off the network
/// when power fails, so "unreachable" is the outage signal. TCP, ICMP and the
/// ARP MAC are combined to keep that signal honest.
/// </summary>
public sealed class ProbeClient : IProbeClient
{
    public async Task<ProbeResult> ProbeHostAsync(
        string host,
        IReadOnlyList<int> ports,
        double timeoutSeconds,
        bool pingEnabled,
        string? expectedMac = null,
        bool detailed = false,
        CancellationToken token = default)
    {
        var started = Stopwatch.StartNew();
        var pingOk = false;
        var openPorts = new List<int>();

        if (pingEnabled)
            pingOk = await PingAsync(host, (int)Math.Max(200, timeoutSeconds * 1000), token)
                .ConfigureAwait(false);

        foreach (var port in ports)
        {
            if (await TcpOpenAsync(host, port, timeoutSeconds, token).ConfigureAwait(false))
            {
                openPorts.Add(port);
                break;
            }
        }

        string? mac = null;
        if (pingOk || openPorts.Count > 0)
            mac = await ArpMacAsync(host, token).ConfigureAwait(false);

        var identity = "";
        if (detailed && openPorts.Count > 0)
            identity = await HttpIdentityAsync(host, openPorts[0], 2.0, token).ConfigureAwait(false);

        var reachable = openPorts.Count > 0 || pingOk;
        var note = "";

        var wanted = NormaliseMac(expectedMac);
        if (reachable && wanted is not null && mac is not null && mac != wanted)
        {
            reachable = false;
            note = $"IP {host} answered from {mac}, expected {wanted} (lease reused, plug considered gone)";
        }

        return new ProbeResult
        {
            Host = host,
            Reachable = reachable,
            OpenPorts = openPorts,
            PingOk = pingOk,
            Mac = mac,
            Identity = identity,
            ElapsedMs = started.ElapsedMilliseconds,
            Note = note,
        };
    }

    /// <summary>Probe every host in parallel; the group is up if any host answers.</summary>
    public async Task<GroupResult> ProbeGroupAsync(
        IReadOnlyList<string> hosts,
        IReadOnlyList<int> ports,
        double timeoutSeconds,
        bool pingEnabled,
        IReadOnlyDictionary<string, string>? macs = null,
        string? expectedMac = null,
        IReadOnlyDictionary<string, string>? labels = null,
        bool detailed = false,
        CancellationToken token = default)
    {
        labels ??= new Dictionary<string, string>();
        macs ??= new Dictionary<string, string>();

        var unique = hosts.Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (unique.Count == 0)
        {
            return new GroupResult
            {
                Results = new[]
                {
                    new ProbeResult { Host = "", Reachable = false, Note = "no hosts configured" },
                },
                Labels = labels,
            };
        }

        var tasks = unique.Select((host, index) =>
        {
            // The expected MAC belongs to the primary sensor only. Applying it to
            // every host would mark a second sensor down for having its own MAC.
            var wanted = macs.TryGetValue(host, out var mapped)
                ? mapped
                : index == 0 ? expectedMac : null;
            return ProbeHostAsync(host, ports, timeoutSeconds, pingEnabled, wanted, detailed, token);
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new GroupResult { Results = results, Labels = labels };
    }

    private static async Task<bool> TcpOpenAsync(
        string host, int port, double timeoutSeconds, CancellationToken token)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> PingAsync(string host, int timeoutMs, CancellationToken token)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, timeoutMs).WaitAsync(token).ConfigureAwait(false);
            return reply.Status == IPStatus.Success;
        }
        catch (Exception ex) when (ex is PingException or SocketException
                                       or ArgumentException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<string?> ArpMacAsync(string host, CancellationToken token)
    {
        try
        {
            var address = await ResolveIPv4Async(host, token).ConfigureAwait(false);
            if (address is null)
                return null;
            return await Task.Run(() => SendArp(address), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<IPAddress?> ResolveIPv4Async(string host, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var parsed))
            return parsed.AddressFamily == AddressFamily.InterNetwork ? parsed : null;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
            return addresses.FirstOrDefault(address =>
                address.AddressFamily == AddressFamily.InterNetwork);
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolve a LAN address to its MAC with the native ARP helper. This used to
    /// shell out to arp.exe; SendARP is the same lookup without an external tool.
    /// </summary>
    private static string? SendArp(IPAddress address)
    {
        var destination = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
        var mac = new byte[6];
        uint length = (uint)mac.Length;
        if (SendARP(destination, 0, mac, ref length) != 0 || length < 6)
            return null;
        return string.Join(":", mac.Select(value => value.ToString("x2")));
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destination, uint source, byte[] mac, ref uint length);

    /// <summary>Every usable local IPv4 address, used by --discover.</summary>
    public static IReadOnlyList<IPAddress> LocalIPv4Addresses()
    {
        var found = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or
                        NetworkInterfaceType.Tunnel)
                    continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    var bytes = address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                        continue;
                    if (!found.Contains(address))
                        found.Add(address);
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        return found;
    }

    /// <summary>Scan the /24 around every local address for open plug ports.</summary>
    public async Task<IReadOnlyList<ProbeResult>> ScanSubnetAsync(
        IReadOnlyList<int> ports,
        double timeoutSeconds = 0.35,
        CancellationToken token = default)
    {
        var locals = LocalIPv4Addresses();
        var hosts = new SortedSet<uint>();
        foreach (var local in locals)
        {
            var bytes = local.GetAddressBytes();
            var prefix = (uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8;
            for (uint hose = 1; hose <= 254; hose++)
            {
                var candidate = prefix | hose;
                if (candidate == BitConverter.ToUInt32(bytes, 0))
                    continue;
                hosts.Add(candidate);
            }
        }

        using var gate = new SemaphoreSlim(64);
        var tasks = hosts.Select(async value =>
        {
            var address = new IPAddress(new[]
            {
                (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value,
            });
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await ProbeHostAsync(address.ToString(), ports, timeoutSeconds,
                    pingEnabled: false, detailed: true, token: token).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results
            .Where(result => result.Reachable)
            .OrderBy(result => IPAddress.TryParse(result.Host, out var address)
                ? BitConverter.ToUInt32(address.GetAddressBytes(), 0)
                : 0)
            .ToList();
    }

    private static async Task<string> HttpIdentityAsync(
        string host, int port, double timeoutSeconds, CancellationToken token)
    {
        try
        {
            using var client = new TcpClient();
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await client.ConnectAsync(host, port, connectTimeout.Token).ConfigureAwait(false);

            var request =
                $"GET / HTTP/1.1\r\nHost: {host}\r\nUser-Agent: upsguard\r\nConnection: close\r\n\r\n";
            var bytes = System.Text.Encoding.ASCII.GetBytes(request);
            using var stream = client.GetStream();
            await stream.WriteAsync(bytes, token).ConfigureAwait(false);

            var buffer = new byte[4096];
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var read = await stream.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false);
            if (read <= 0)
                return "";

            var text = System.Text.Encoding.Latin1.GetString(buffer, 0, read);
            var lines = text.Split('\n');
            var status = lines.Length > 0 ? lines[0].Trim() : "";
            var server = lines
                .FirstOrDefault(l => l.StartsWith("Server:", StringComparison.OrdinalIgnoreCase))?
                .Trim() ?? "";
            var label = string.Join(" ", new[] { status, server }.Where(s => s.Length > 0));
            return label.Length > 120 ? label[..120] : label;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            return "";
        }
    }

    public static string? NormaliseMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
            return null;
        var digits = new string(mac.ToLowerInvariant().Where(c => Uri.IsHexDigit(c)).ToArray());
        if (digits.Length != 12)
            return null;
        return string.Join(":", Enumerable.Range(0, 6).Select(i => digits.Substring(i * 2, 2)));
    }
}
