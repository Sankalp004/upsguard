using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace UPSGuard.Core.Probe;

/// <summary>
/// The PC's own view of the local network.
///
/// When this PC's Wi-Fi link drops, the sensor becomes unreachable too. That is
/// a network problem, not a mains outage, and the monitor must not start a
/// shutdown countdown for it. A real outage of the router (on mains) looks the
/// same from here, which is why the existing LAN-down grace still applies.
/// </summary>
public static class LocalNetwork
{
    /// <summary>
    /// True when an interface that is actually up still holds an IPv4 address
    /// in the same subnet as <paramref name="host"/>. A hostname cannot be
    /// checked, so it is assumed reachable rather than guessed as down.
    /// </summary>
    public static bool HasAddressInSubnet(string host)
    {
        if (!IPAddress.TryParse(host, out var target) ||
            target.AddressFamily != AddressFamily.InterNetwork)
            return true;

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or
                    NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (unicast.IPv4Mask is not { } mask)
                        continue;
                    if (SubnetContains(unicast.Address, mask, target))
                        return true;
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or
                                       PlatformNotSupportedException or
                                       InvalidOperationException)
        {
        }
        return false;
    }

    /// <summary>Default IPv4 gateways of the interfaces that are up.</summary>
    public static IReadOnlyList<string> Gateways()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or
                    NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var gateway in nic.GetIPProperties().GatewayAddresses)
                {
                    if (gateway?.Address is not { } address)
                        continue;
                    if (address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    var text = address.ToString();
                    if (text == "0.0.0.0" || list.Contains(text))
                        continue;
                    list.Add(text);
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or
                                       PlatformNotSupportedException or
                                       InvalidOperationException)
        {
        }
        return list;
    }

    /// <summary>IPv4 subnet test, exposed so the rule can be tested offline.</summary>
    public static bool SubnetContains(IPAddress address, IPAddress mask, IPAddress host)
    {
        var a = address.GetAddressBytes();
        var m = mask.GetAddressBytes();
        var h = host.GetAddressBytes();
        if (a.Length != 4 || m.Length != 4 || h.Length != 4)
            return false;
        for (var i = 0; i < 4; i++)
        {
            if ((a[i] & m[i]) != (h[i] & m[i]))
                return false;
        }
        return true;
    }
}
