using System.Net;
using UPSGuard.Core.Probe;

namespace UPSGuard.Tests;

public class LocalNetworkTests
{
    [Fact]
    public void Address_on_the_same_ipv4_subnet_matches()
    {
        Assert.True(LocalNetwork.SubnetContains(
            IPAddress.Parse("192.168.1.4"),
            IPAddress.Parse("255.255.255.0"),
            IPAddress.Parse("192.168.1.2")));
    }

    [Fact]
    public void Address_on_another_subnet_does_not_match()
    {
        Assert.False(LocalNetwork.SubnetContains(
            IPAddress.Parse("192.168.1.4"),
            IPAddress.Parse("255.255.255.0"),
            IPAddress.Parse("192.168.2.2")));
    }

    [Fact]
    public void A_wide_mask_still_matches_inside_the_range()
    {
        Assert.True(LocalNetwork.SubnetContains(
            IPAddress.Parse("10.8.0.3"),
            IPAddress.Parse("255.255.0.0"),
            IPAddress.Parse("10.8.44.2")));
    }

    [Fact]
    public void Ipv6_addresses_never_match()
    {
        Assert.False(LocalNetwork.SubnetContains(
            IPAddress.Parse("192.168.1.4"),
            IPAddress.Parse("255.255.255.0"),
            IPAddress.Parse("fe80::1")));
    }
}
