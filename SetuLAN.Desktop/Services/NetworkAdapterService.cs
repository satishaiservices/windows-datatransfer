using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Enumerates active local IPv4 network adapters (Ethernet and Wi-Fi), including direct
/// laptop-to-laptop link-local APIPA (169.254.x.x) addresses.
/// Operates 100% offline using only local OS adapter metadata — zero internet calls.
/// </summary>
public sealed class NetworkAdapterService
{
    public IReadOnlyList<NetworkAdapterInfo> GetActiveAdapters()
    {
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return [];
        }

        return FilterAndPrioritize(interfaces);
    }

    /// <summary>
    /// Returns the preferred default adapter: Ethernet first (preferring routed LAN IP over APIPA
    /// when both exist on Ethernet), otherwise Wi-Fi.
    /// </summary>
    public NetworkAdapterInfo? GetPreferredAdapter(IReadOnlyList<NetworkAdapterInfo>? candidates = null)
    {
        var list = candidates ?? GetActiveAdapters();
        return list.FirstOrDefault();
    }

    public static bool IsApipaAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }

    public static bool IsEthernetOrWiFi(NetworkInterfaceType type) => type is
        NetworkInterfaceType.Ethernet or
        NetworkInterfaceType.Ethernet3Megabit or
        NetworkInterfaceType.FastEthernetT or
        NetworkInterfaceType.FastEthernetFx or
        NetworkInterfaceType.GigabitEthernet or
        NetworkInterfaceType.Wireless80211;

    /// <summary>
    /// Pure helper for prioritizing enumerated adapter records so selection logic is easily unit-tested.
    /// Priority: Ethernet (non-APIPA) -> Ethernet (APIPA 169.254.x.x) -> Wi-Fi (non-APIPA) -> Wi-Fi (APIPA).
    /// </summary>
    public static IReadOnlyList<NetworkAdapterInfo> SortAdapters(IEnumerable<NetworkAdapterInfo> adapters)
    {
        return adapters
            .OrderBy(GetPriorityRank)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.IpAddress.ToString(), StringComparer.Ordinal)
            .ToList();
    }

    private static int GetPriorityRank(NetworkAdapterInfo adapter)
    {
        if (adapter.IsEthernet && !adapter.IsLinkLocalApipa) return 0;
        if (adapter.IsEthernet && adapter.IsLinkLocalApipa) return 1;
        if (adapter.IsWiFi && !adapter.IsLinkLocalApipa) return 2;
        if (adapter.IsWiFi && adapter.IsLinkLocalApipa) return 3;
        return 4;
    }

    private static IReadOnlyList<NetworkAdapterInfo> FilterAndPrioritize(NetworkInterface[] interfaces)
    {
        var results = new List<NetworkAdapterInfo>();

        foreach (var nic in interfaces)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (!IsEthernetOrWiFi(nic.NetworkInterfaceType)) continue;
            if (IsVirtualOrIgnoredDescription(nic.Description, nic.Name)) continue;

            IPInterfaceProperties ipProps;
            try
            {
                ipProps = nic.GetIPProperties();
            }
            catch
            {
                continue;
            }

            foreach (var unicast in ipProps.UnicastAddresses)
            {
                var ip = unicast.Address;
                if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(ip)) continue;
                if (Equals(ip, IPAddress.Any) || Equals(ip, IPAddress.None)) continue;

                results.Add(new NetworkAdapterInfo(
                    Id: nic.Id,
                    Name: nic.Name,
                    Description: nic.Description,
                    InterfaceType: nic.NetworkInterfaceType,
                    IpAddress: ip,
                    IsLinkLocalApipa: IsApipaAddress(ip)));
            }
        }

        return SortAdapters(results);
    }

    private static bool IsVirtualOrIgnoredDescription(string description, string name)
    {
        // Skip common hypervisor/VPN virtual adapters unless they're genuine physical Ethernet/Wi-Fi.
        // Keep physical USB-to-Ethernet / Thunderbolt / direct Ethernet adapters (which may use APIPA 169.254.x.x).
        var combined = $"{name} {description}".ToLowerInvariant();
        return combined.Contains("loopback", StringComparison.Ordinal)
            || combined.Contains("vmware", StringComparison.Ordinal)
            || combined.Contains("virtualbox", StringComparison.Ordinal)
            || combined.Contains("vethernet (wsl", StringComparison.Ordinal)
            || combined.Contains("vethernet (default switch", StringComparison.Ordinal)
            || combined.Contains("teredo", StringComparison.Ordinal)
            || combined.Contains("isatap", StringComparison.Ordinal);
    }
}
