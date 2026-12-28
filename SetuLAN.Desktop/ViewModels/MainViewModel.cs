using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;

namespace SetuLAN.Desktop.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly NetworkAdapterService _adapterService;
    private readonly SessionSecurityService _sessionSecurity;
    private readonly LocalTransferServer _server;
    private readonly MdnsDiscoveryService _mdns;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _uiClock;

    private NetworkAdapterInfo? _selectedAdapter;
    private bool _isSharing;
    private bool _isPaired;
    private string _pinDisplay = "----";
    private string _pairingUrl = "Session stopped";
    private string _autoOffDisplay = "05:00";
    private string _statusMessage = "Ready. Select a network adapter and start sharing.";
    private int _activeOutgoingCount;
    private BitmapImage? _qrCodeImage;

    public ObservableCollection<NetworkAdapterInfo> Adapters { get; } = [];
    public ObservableCollection<SharedItem> SharedItems { get; } = [];
    public ObservableCollection<ReceivedFile> ReceivedFiles { get; } = [];
    public ObservableCollection<ActiveTransfer> ActiveTransfers { get; } = [];
    public ObservableCollection<NearbyDevice> NearbyDevices => _mdns.NearbyDevices;

    public event PropertyChangedEventHandler? PropertyChanged;

    public NetworkAdapterInfo? SelectedAdapter
    {
        get => _selectedAdapter;
        set { if (SetField(ref _selectedAdapter, value)) OnPropertyChanged(nameof(CanStartSharing)); }
    }

    public bool IsSharing
    {
        get => _isSharing;
        private set
        {
            if (SetField(ref _isSharing, value))
            {
                OnPropertyChanged(nameof(IsNotSharing));
                OnPropertyChanged(nameof(CanStartSharing));
                OnPropertyChanged(nameof(SessionStateLabel));
            }
        }
    }

    public bool IsNotSharing => !IsSharing;

    public bool IsPaired
    {
        get => _isPaired;
        private set
        {
            if (SetField(ref _isPaired, value))
            {
                OnPropertyChanged(nameof(PairingStatusLabel));
            }
        }
    }

    public bool CanStartSharing => !IsSharing && SelectedAdapter is not null;
    public string SessionStateLabel => IsSharing ? "Active (Offline LAN)" : "Stopped";
    public string PairingStatusLabel => IsPaired ? "Paired (1-to-1)" : "Waiting for peer";
    public string ReceiveDirectory => _server.ReceiveDirectory;

    public string PinDisplay
    {
        get => _pinDisplay;
        private set => SetField(ref _pinDisplay, value);
    }

    public string PairingUrl
    {
        get => _pairingUrl;
        private set => SetField(ref _pairingUrl, value);
    }

    public string AutoOffDisplay
    {
        get => _autoOffDisplay;
        private set => SetField(ref _autoOffDisplay, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public int ActiveOutgoingCount
    {
        get => _activeOutgoingCount;
        private set => SetField(ref _activeOutgoingCount, value);
    }

    public BitmapImage? QrCodeImage
    {
        get => _qrCodeImage;
        private set => SetField(ref _qrCodeImage, value);
    }

    public MainViewModel()
    {
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _adapterService = new NetworkAdapterService();
        _sessionSecurity = new SessionSecurityService();
        _server = new LocalTransferServer(_sessionSecurity);
        _mdns = new MdnsDiscoveryService(action =>
        {
            if (_dispatcher.CheckAccess()) action();
            else _dispatcher.BeginInvoke(action);
        });

        _sessionSecurity.SessionStateChanged += snapshot => _dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
        _sessionSecurity.SessionAutoTimedOut += () => _dispatcher.BeginInvoke(async () =>
        {
            StatusMessage = "Session auto-stopped after 5 minutes of inactivity.";
            await StopSharingAsync();
        });

        _server.FileReceived += file => _dispatcher.BeginInvoke(() => ReceivedFiles.Insert(0, file));
        _server.TransferProgress += transfer => _dispatcher.BeginInvoke(() => UpsertActiveTransfer(transfer));
        _server.TransferCompleted += id => _dispatcher.BeginInvoke(() => RemoveActiveTransfer(id));
        _server.ActiveOutgoingDelta += delta => _dispatcher.BeginInvoke(() =>
            ActiveOutgoingCount = Math.Max(0, ActiveOutgoingCount + delta));

        _uiClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiClock.Tick += (_, _) =>
        {
            if (IsSharing)
            {
                var remaining = Math.Max(0, _sessionSecurity.GetRemainingAutoOffSeconds());
                AutoOffDisplay = $"{remaining / 60:D2}:{remaining % 60:D2}";
            }
        };
        _uiClock.Start();

        RefreshAdapters();
    }

    public void RefreshAdapters()
    {
        var previousIp = SelectedAdapter?.IpAddress.ToString();
        var active = _adapterService.GetActiveAdapters();

        Adapters.Clear();
        foreach (var adapter in active)
        {
            Adapters.Add(adapter);
        }

        SelectedAdapter = active.FirstOrDefault(a => a.IpAddress.ToString() == previousIp)
            ?? _adapterService.GetPreferredAdapter(active);

        StatusMessage = Adapters.Count == 0
            ? "No active Ethernet or Wi-Fi IPv4 adapter detected."
            : $"Found {Adapters.Count} active adapter(s). Default: {SelectedAdapter?.KindLabel}.";
    }

    public async Task StartSharingAsync()
    {
        var adapter = SelectedAdapter;
        if (adapter is null)
        {
            StatusMessage = "Select an active Ethernet or Wi-Fi adapter first.";
            return;
        }

        try
        {
            int actualPort;
            try
            {
                actualPort = await _server.StartAsync(adapter.IpAddress, SessionSecurityService.DefaultPort);
            }
            catch
            {
                // Fall back to an ephemeral port if 8080 is already occupied.
                actualPort = await _server.StartAsync(adapter.IpAddress, 0);
            }

            var snapshot = _sessionSecurity.StartSession(adapter.IpAddress.ToString(), actualPort);
            ApplySnapshot(snapshot);

            try
            {
                _mdns.StartAdvertisingAndDiscovery(actualPort, adapter.IpAddress);
            }
            catch (Exception mdnsEx)
            {
                StatusMessage = $"Server active, but mDNS discovery unavailable: {mdnsEx.Message}";
                return;
            }

            StatusMessage = $"Sharing on {adapter.KindLabel} ({adapter.IpAddress}:{actualPort}). Scan the QR code or pair from SetuLAN Android.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to start local server: {ex.Message}";
            await StopSharingAsync();
        }
    }

    public async Task StopSharingAsync()
    {
        _mdns.Stop();
        var snapshot = _sessionSecurity.StopSession();
        await _server.StopAsync();
        ApplySnapshot(snapshot);
        ActiveTransfers.Clear();
        ActiveOutgoingCount = 0;
        if (StatusMessage.StartsWith("Sharing on", StringComparison.Ordinal))
        {
            StatusMessage = "Sharing stopped.";
        }
    }

    public void ResetSession()
    {
        if (!IsSharing)
        {
            StatusMessage = "Start sharing before resetting the session.";
            return;
        }

        var snapshot = _sessionSecurity.ResetSession();
        ApplySnapshot(snapshot);
        StatusMessage = $"Session reset. New 4-digit PIN: {snapshot.Pin}. All prior tokens revoked.";
    }

    public void AddSharedPaths(IEnumerable<string> paths)
    {
        int added = 0;
        int rejected = 0;
        foreach (var path in paths)
        {
            var item = _sessionSecurity.RegisterSharedPath(path);
            if (item is not null)
            {
                SharedItems.Add(item);
                added++;
            }
            else
            {
                rejected++;
            }
        }

        StatusMessage = rejected > 0
            ? $"Added {added} item(s); skipped {rejected} disallowed file type(s)."
            : $"Added {added} item(s) to share list.";
    }

    public void RemoveSharedItem(SharedItem? item)
    {
        if (item is null) return;
        _sessionSecurity.RemoveSharedItem(item.Id);
        SharedItems.Remove(item);
    }

    public void ClearSharedItems()
    {
        _sessionSecurity.ClearSharedItems();
        SharedItems.Clear();
        StatusMessage = "Cleared shared items list.";
    }

    private void ApplySnapshot(SessionStateSnapshot snapshot)
    {
        IsSharing = snapshot.IsActive;
        IsPaired = snapshot.IsPaired;
        PinDisplay = snapshot.IsActive && !string.IsNullOrEmpty(snapshot.Pin) ? snapshot.Pin : "----";
        PairingUrl = snapshot.PairingUrl ?? "Session stopped";
        AutoOffDisplay = snapshot.FormattedAutoOff;

        if (!string.IsNullOrEmpty(snapshot.PairingUrl))
        {
            try
            {
                QrCodeImage = QrCodeService.GenerateBitmapImage(snapshot.PairingUrl, pixelsPerModule: 8);
            }
            catch
            {
                QrCodeImage = null;
            }
        }
        else
        {
            QrCodeImage = null;
        }
    }

    private void UpsertActiveTransfer(ActiveTransfer transfer)
    {
        for (int i = 0; i < ActiveTransfers.Count; i++)
        {
            if (ActiveTransfers[i].Id == transfer.Id)
            {
                ActiveTransfers[i] = transfer;
                return;
            }
        }
        ActiveTransfers.Add(transfer);
    }

    private void RemoveActiveTransfer(string id)
    {
        var match = ActiveTransfers.FirstOrDefault(t => t.Id == id);
        if (match is not null)
        {
            ActiveTransfers.Remove(match);
        }
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public async ValueTask DisposeAsync()
    {
        _uiClock.Stop();
        _mdns.Dispose();
        _sessionSecurity.Dispose();
        await _server.DisposeAsync();
    }
}
