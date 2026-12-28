using System.Net;
using System.Net.NetworkInformation;
using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;
using Xunit;

namespace SetuLAN.Tests;

public class NetworkAdapterServiceTests
{
    [Theory]
    [InlineData("169.254.0.1", true)]
    [InlineData("169.254.123.45", true)]
    [InlineData("192.168.1.10", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("fe80::1", false)]
    public void IsApipaAddress_IdentifiesLinkLocalIpv4(string ipText, bool expected)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expected, NetworkAdapterService.IsApipaAddress(ip));
    }

    [Fact]
    public void SortAdapters_PrefersEthernetOverWiFiIncludingApipa()
    {
        var wifi = new NetworkAdapterInfo(
            "w1", "Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211,
            IPAddress.Parse("192.168.1.50"), IsLinkLocalApipa: false);
        var ethApipa = new NetworkAdapterInfo(
            "e2", "Ethernet 2", "USB Gigabit Ethernet", NetworkInterfaceType.Ethernet,
            IPAddress.Parse("169.254.42.99"), IsLinkLocalApipa: true);
        var ethLan = new NetworkAdapterInfo(
            "e1", "Ethernet", "Realtek PCIe GbE", NetworkInterfaceType.Ethernet,
            IPAddress.Parse("192.168.1.100"), IsLinkLocalApipa: false);

        var service = new NetworkAdapterService();
        var sorted = NetworkAdapterService.SortAdapters([wifi, ethApipa, ethLan]);

        Assert.Equal(ethLan, sorted[0]);
        Assert.Equal(ethApipa, sorted[1]);
        Assert.Equal(wifi, sorted[2]);
        Assert.Equal(ethLan, service.GetPreferredAdapter(sorted));
    }

    [Fact]
    public void SortAdapters_FallsBackToWiFiWhenNoEthernet()
    {
        var wifi = new NetworkAdapterInfo(
            "w1", "Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211,
            IPAddress.Parse("192.168.43.12"), IsLinkLocalApipa: false);

        var service = new NetworkAdapterService();
        var sorted = NetworkAdapterService.SortAdapters([wifi]);

        Assert.Equal(wifi, service.GetPreferredAdapter(sorted));
    }

    [Fact]
    public void GetPreferredAdapter_ReturnsEthernetApipaOverWiFiWhenNoRoutedEthernet()
    {
        var wifi = new NetworkAdapterInfo(
            "w1", "Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211,
            IPAddress.Parse("192.168.1.25"), IsLinkLocalApipa: false);
        var ethApipa = new NetworkAdapterInfo(
            "e1", "Ethernet", "Direct Crossover Cable", NetworkInterfaceType.Ethernet,
            IPAddress.Parse("169.254.10.2"), IsLinkLocalApipa: true);

        var service = new NetworkAdapterService();
        var sorted = NetworkAdapterService.SortAdapters([wifi, ethApipa]);

        Assert.Equal(ethApipa, service.GetPreferredAdapter(sorted));
    }
}
