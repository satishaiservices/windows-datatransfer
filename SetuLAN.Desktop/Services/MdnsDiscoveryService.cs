using System.Collections.ObjectModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Makaretu.Dns;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Advertises and discovers `_setulan._tcp.` peers on the local LAN/Ethernet segment
/// using Makaretu.Dns.Multicast.New (mDNS / DNS-SD, 100% offline).
/// Exposes an ObservableCollection of nearby Android and Windows SetuLAN devices.
/// </summary>
public sealed class MdnsDiscoveryService : IDisposable
{
    public const string ServiceType = "_setulan._tcp";
    public const string ServiceTypeWithTrailingDot = "_setulan._tcp.";

    private readonly Action<Action> _dispatchToUi;
    private readonly object _sync = new();
    private MulticastService? _multicast;
    private ServiceDiscovery? _serviceDiscovery;
    private ServiceProfile? _localProfile;
    private string? _localInstanceName;
    private Timer? _reQueryTimer;
    private bool _disposed;

    public ObservableCollection<NearbyDevice> NearbyDevices { get; } = [];

    public bool IsRunning
    {
        get { lock (_sync) return _serviceDiscovery is not null; }
    }

    public MdnsDiscoveryService(Action<Action>? dispatchToUi = null)
    {
        _dispatchToUi = dispatchToUi ?? (action => action());
    }

    public void StartAdvertisingAndDiscovery(int port, IPAddress? preferredAddress = null, string? deviceLabel = null)
    {
        Stop();

        var safeLabel = string.IsNullOrWhiteSpace(deviceLabel)
            ? Environment.MachineName
            : deviceLabel.Trim();
        var instanceName = $"SetuLAN-{safeLabel}";

        Func<IEnumerable<NetworkInterface>, IEnumerable<NetworkInterface>>? filter = null;
        if (preferredAddress is not null)
        {
            filter = nics =>
            {
                var matching = nics.Where(n => HasAddress(n, preferredAddress)).ToList();
                return matching.Count > 0 ? matching : nics;
            };
        }

        var mdns = filter is not null ? new MulticastService(filter) : new MulticastService();
        var sd = new ServiceDiscovery(mdns);

        var profile = new ServiceProfile(instanceName, ServiceType, (ushort)port);
        profile.AddProperty("platform", "windows");
        profile.AddProperty("app", "SetuLAN");
        profile.AddProperty("version", "1.0.0");

        if (preferredAddress is not null)
        {
            profile.Resources.Add(new ARecord
            {
                Name = profile.HostName,
                Address = preferredAddress
            });
        }

        sd.ServiceInstanceDiscovered += OnServiceInstanceDiscovered;
        sd.ServiceInstanceShutdown += OnServiceInstanceShutdown;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _multicast = mdns;
            _serviceDiscovery = sd;
            _localProfile = profile;
            _localInstanceName = instanceName;
        }

        try
        {
            mdns.Start();
            sd.Advertise(profile);
            sd.QueryServiceInstances(ServiceType);

            _reQueryTimer = new Timer(_ =>
            {
                lock (_sync)
                {
                    try
                    {
                        _serviceDiscovery?.QueryServiceInstances(ServiceType);
                    }
                    catch
                    {
                        // Ignore transient offline interface changes.
                    }
                }
            }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15));
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        MulticastService? mdns;
        ServiceDiscovery? sd;
        ServiceProfile? profile;
        Timer? timer;

        lock (_sync)
        {
            timer = _reQueryTimer;
            _reQueryTimer = null;
            sd = _serviceDiscovery;
            _serviceDiscovery = null;
            mdns = _multicast;
            _multicast = null;
            profile = _localProfile;
            _localProfile = null;
            _localInstanceName = null;
        }

        timer?.Dispose();

        if (sd is not null)
        {
            sd.ServiceInstanceDiscovered -= OnServiceInstanceDiscovered;
            sd.ServiceInstanceShutdown -= OnServiceInstanceShutdown;
            if (profile is not null)
            {
                try { sd.Unadvertise(profile); } catch { /* ignore */ }
            }
            try { sd.Dispose(); } catch { /* ignore */ }
        }

        if (mdns is not null)
        {
            try { mdns.Stop(); } catch { /* ignore */ }
            try { mdns.Dispose(); } catch { /* ignore */ }
        }

        _dispatchToUi(() => NearbyDevices.Clear());
    }

    private void OnServiceInstanceDiscovered(object? sender, ServiceInstanceDiscoveryEventArgs e)
    {
        var fullName = e.ServiceInstanceName.ToString();
        if (!fullName.Contains(ServiceType, StringComparison.OrdinalIgnoreCase)) return;

        var instanceId = e.ServiceInstanceName.Labels.FirstOrDefault() ?? fullName;
        if (!string.IsNullOrEmpty(_localInstanceName) &&
            string.Equals(instanceId, _localInstanceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var allRecords = e.Message.Answers.Concat(e.Message.AdditionalRecords).ToList();
        var srv = allRecords.OfType<SRVRecord>().FirstOrDefault(r =>
            r.Name.ToString().Equals(fullName, StringComparison.OrdinalIgnoreCase))
            ?? allRecords.OfType<SRVRecord>().FirstOrDefault();

        if (srv is null) return;

        var ipRecord = allRecords.OfType<AddressRecord>()
            .FirstOrDefault(r => r.Address.AddressFamily == AddressFamily.InterNetwork &&
                                 r.Name.ToString().Equals(srv.Target.ToString(), StringComparison.OrdinalIgnoreCase))
            ?? allRecords.OfType<AddressRecord>()
                .FirstOrDefault(r => r.Address.AddressFamily == AddressFamily.InterNetwork);

        if (ipRecord is null) return;

        var txt = allRecords.OfType<TXTRecord>().FirstOrDefault(r =>
            r.Name.ToString().Equals(fullName, StringComparison.OrdinalIgnoreCase));
        var platform = ParsePlatformFromTxt(txt);

        var friendlyName = instanceId.StartsWith("SetuLAN-", StringComparison.OrdinalIgnoreCase)
            ? instanceId["SetuLAN-".Length..]
            : instanceId;
        if (string.IsNullOrWhiteSpace(friendlyName)) friendlyName = "LAN Device";

        var device = new NearbyDevice
        {
            Id = instanceId,
            Name = friendlyName,
            Host = ipRecord.Address.ToString(),
            Port = srv.Port,
            Platform = platform,
            LastSeen = DateTimeOffset.UtcNow
        };

        _dispatchToUi(() =>
        {
            var existing = NearbyDevices.FirstOrDefault(d =>
                string.Equals(d.Id, device.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                NearbyDevices.Remove(existing);
            }
            NearbyDevices.Add(device);
        });
    }

    private void OnServiceInstanceShutdown(object? sender, ServiceInstanceShutdownEventArgs e)
    {
        var instanceId = e.ServiceInstanceName.Labels.FirstOrDefault() ?? e.ServiceInstanceName.ToString();
        _dispatchToUi(() =>
        {
            var existing = NearbyDevices.FirstOrDefault(d =>
                string.Equals(d.Id, instanceId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                NearbyDevices.Remove(existing);
            }
        });
    }

    private static string ParsePlatformFromTxt(TXTRecord? txt)
    {
        if (txt?.Strings is null) return "Android";
        foreach (var entry in txt.Strings)
        {
            if (entry.StartsWith("platform=", StringComparison.OrdinalIgnoreCase))
            {
                var value = entry["platform=".Length..].Trim();
                if (!string.IsNullOrEmpty(value))
                {
                    return char.ToUpperInvariant(value[0]) + value[1..];
                }
            }
        }
        return "Android";
    }

    private static bool HasAddress(NetworkInterface nic, IPAddress target)
    {
        try
        {
            return nic.GetIPProperties().UnicastAddresses
                .Any(u => u.Address.Equals(target));
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}
