using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;

namespace SetuLAN.Desktop.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly AppStorageService _storage;
    private readonly AppSettings _settings;
    private readonly NetworkAdapterService _adapterService;
    private readonly SessionSecurityService _sessionSecurity;
    private readonly LocalTransferServer _server;
    private readonly MdnsDiscoveryService _mdns;
    private readonly PeerPairingClient _peerClient;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _uiClock;

    private CancellationTokenSource _peerTransferCts = new();
    private bool _suppressAdapterRebind;
    private bool _isDisposed;
    private bool _lastAppliedIsNight;

    private NetworkAdapterInfo? _selectedAdapter;
    private NearbyDevice? _selectedNearbyDevice;
    private NearbyDevice? _pairedPeerDevice;
    private string? _pairedPeerToken;
    private string _peerPinInput = string.Empty;
    private string _peerBrowseSubPath = string.Empty;
    private string? _peerCurrentFolderId;
    private string _peerStatusMessage = "Select a nearby SetuLAN device to browse & download files.";

    private int _selectedTabIndex;
    private bool _isSharing;
    private bool _isPaired;
    private string _pinDisplay = "----";
    private string _pairingUrl = "Starting session...";
    private string _autoOffDisplay = "05:00";
    private string _statusMessage = "Ready.";
    private BitmapImage? _qrCodeImage;

    public ObservableCollection<NetworkAdapterInfo> Adapters { get; } = [];
    public ObservableCollection<SharedItem> SharedItems { get; } = [];
    public ObservableCollection<RemoteSharedFile> RemoteFiles { get; } = [];
    public ObservableCollection<ActiveTransfer> ActiveDownloadTransfers { get; } = [];
    public ObservableCollection<ActiveTransfer> ActiveUploadTransfers { get; } = [];
    public ObservableCollection<TransferHistoryEntry> DownloadHistory { get; } = [];
    public ObservableCollection<TransferHistoryEntry> UploadHistory { get; } = [];
    public ObservableCollection<NearbyDevice> NearbyDevices => _mdns.NearbyDevices;

    public ICommand ToggleThemeModeCommand { get; }
    public ICommand TogglePaletteCommand { get; }
    public ICommand PowerStopSessionCommand { get; }
    public ICommand RefreshAdaptersCommand { get; }
    public ICommand ClearSharedItemsCommand { get; }
    public ICommand RemoveSharedItemCommand { get; }
    public ICommand DeleteDownloadHistoryCommand { get; }
    public ICommand DeleteUploadHistoryCommand { get; }
    public ICommand PairWithPeerCommand { get; }
    public ICommand DisconnectPeerCommand { get; }
    public ICommand RefreshPeerFilesCommand { get; }
    public ICommand PeerBackFolderCommand { get; }
    public ICommand DownloadRemoteItemCommand { get; }
    public ICommand OpenRemoteFolderCommand { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetField(ref _selectedTabIndex, value);
    }

    public NetworkAdapterInfo? SelectedAdapter
    {
        get => _selectedAdapter;
        set
        {
            if (SetField(ref _selectedAdapter, value))
            {
                _settings.PreferredAdapterIp = value?.IpAddress.ToString();
                _storage.SaveSettings(_settings);
                if (!_suppressAdapterRebind && value is not null && IsSharing)
                {
                    _ = RebindAdapterAsync(value);
                }
            }
        }
    }

    public NearbyDevice? SelectedNearbyDevice
    {
        get => _selectedNearbyDevice;
        set => SetField(ref _selectedNearbyDevice, value);
    }

    public bool IsPeerConnected => _pairedPeerDevice is not null && !string.IsNullOrEmpty(_pairedPeerToken);
    public string PairedPeerLabel => _pairedPeerDevice is null ? "Not paired" : $"{_pairedPeerDevice.Name} ({_pairedPeerDevice.EndpointDisplay})";
    public string PeerBrowseLocation => string.IsNullOrEmpty(_peerCurrentFolderId)
        ? "Shared Root"
        : (string.IsNullOrEmpty(_peerBrowseSubPath) ? "Folder Root" : _peerBrowseSubPath);
    public bool CanNavigateBackPeer => !string.IsNullOrEmpty(_peerCurrentFolderId);

    public string PeerPinInput
    {
        get => _peerPinInput;
        set => SetField(ref _peerPinInput, value);
    }

    public string PeerStatusMessage
    {
        get => _peerStatusMessage;
        private set => SetField(ref _peerStatusMessage, value);
    }

    public bool IsSharing
    {
        get => _isSharing;
        private set
        {
            if (SetField(ref _isSharing, value))
            {
                OnPropertyChanged(nameof(SessionStateLabel));
            }
        }
    }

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

    public string SessionStateLabel => IsSharing ? "Online (Offline LAN)" : "Stopped";
    public string PairingStatusLabel => IsPaired ? "Peer Connected (1-to-1)" : "Waiting for peer";
    public string ReceiveDirectory => _server.ReceiveDirectory;

    public string ThemeToggleLabel
    {
        get
        {
            bool isNight = ThemeManager.ResolveIsNight(_settings.ThemeMode, DateTime.Now);
            return _settings.ThemeMode == ThemeMode.Auto
                ? (isNight ? "Auto · Night" : "Auto · Day")
                : (isNight ? "Night" : "Day");
        }
    }

    public string PaletteLabel => ThemeManager.GetPaletteDisplayName(_settings.Palette);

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

    public BitmapImage? QrCodeImage
    {
        get => _qrCodeImage;
        private set => SetField(ref _qrCodeImage, value);
    }

    public bool HasDownloadHistory => DownloadHistory.Count > 0;
    public bool HasUploadHistory => UploadHistory.Count > 0;
    public bool HasActiveDownloads => ActiveDownloadTransfers.Count > 0;
    public bool HasActiveUploads => ActiveUploadTransfers.Count > 0;
    public bool HasSharedItems => SharedItems.Count > 0;
    public bool HasNearbyDevices => NearbyDevices.Count > 0;

    public MainViewModel(AppStorageService? storage = null, AppSettings? initialSettings = null)
    {
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _storage = storage ?? new AppStorageService();
        _settings = initialSettings ?? _storage.LoadSettings();
        _lastAppliedIsNight = ThemeManager.ResolveIsNight(_settings.ThemeMode, DateTime.Now);

        _adapterService = new NetworkAdapterService();
        _sessionSecurity = new SessionSecurityService();
        _server = new LocalTransferServer(_sessionSecurity);
        _peerClient = new PeerPairingClient(_server.ReceiveDirectory);
        _mdns = new MdnsDiscoveryService(action =>
        {
            if (_dispatcher.CheckAccess()) action();
            else _dispatcher.BeginInvoke(action);
        });

        NearbyDevices.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNearbyDevices));
        SharedItems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasSharedItems));
        DownloadHistory.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasDownloadHistory));
        UploadHistory.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasUploadHistory));
        ActiveDownloadTransfers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasActiveDownloads));
        ActiveUploadTransfers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasActiveUploads));

        ToggleThemeModeCommand = new RelayCommand(CycleThemeMode);
        TogglePaletteCommand = new RelayCommand(TogglePalette);
        PowerStopSessionCommand = new AsyncRelayCommand(PowerStopAndResetSessionAsync);
        RefreshAdaptersCommand = new RelayCommand(RefreshAdapters);
        ClearSharedItemsCommand = new RelayCommand(ClearSharedItems, () => SharedItems.Count > 0);
        RemoveSharedItemCommand = new RelayCommand(param => RemoveSharedItem(param as SharedItem));
        DeleteDownloadHistoryCommand = new RelayCommand(param => DeleteHistoryEntry(param as TransferHistoryEntry, TransferDirection.Download));
        DeleteUploadHistoryCommand = new RelayCommand(param => DeleteHistoryEntry(param as TransferHistoryEntry, TransferDirection.Upload));
        PairWithPeerCommand = new AsyncRelayCommand(PairWithSelectedPeerAsync);
        DisconnectPeerCommand = new RelayCommand(DisconnectPeer, () => IsPeerConnected);
        RefreshPeerFilesCommand = new AsyncRelayCommand(RefreshPeerFilesAsync, () => IsPeerConnected);
        PeerBackFolderCommand = new AsyncRelayCommand(NavigateBackPeerAsync, () => CanNavigateBackPeer);
        DownloadRemoteItemCommand = new AsyncRelayCommand(param => DownloadRemoteItemAsync(param as RemoteSharedFile));
        OpenRemoteFolderCommand = new AsyncRelayCommand(param => OpenRemoteFolderAsync(param as RemoteSharedFile));

        LoadHistory();

        _sessionSecurity.SessionStateChanged += snapshot => _dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
        _sessionSecurity.SessionAutoTimedOut += () => _dispatcher.BeginInvoke(() =>
        {
            StatusMessage = "Session auto-reset after 5 minutes of inactivity. Starting fresh PIN.";
            _storage.AppendLog("Inactivity auto-off triggered; rotating session.");
            var snapshot = _sessionSecurity.ResetSession();
            ApplySnapshot(snapshot);
        });

        _server.FileReceived += file => _dispatcher.BeginInvoke(() =>
        {
            RecordHistoryEntry(new TransferHistoryEntry(
                Id: file.Id,
                FileName: file.DisplayName,
                SizeBytes: file.SizeBytes,
                PeerLabel: "Paired Peer",
                Direction: TransferDirection.Download,
                CompletedAt: file.ReceivedAt,
                Status: "Received",
                LocalPath: file.SavedPath));
        });

        _server.FileSent += entry => _dispatcher.BeginInvoke(() => RecordHistoryEntry(entry));
        _server.TransferProgress += transfer => _dispatcher.BeginInvoke(() => UpsertActiveTransfer(transfer));
        _server.TransferCompleted += id => _dispatcher.BeginInvoke(() => RemoveActiveTransfer(id));

        _uiClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiClock.Tick += OnUiClockTick;
        _uiClock.Start();

        RefreshAdapters();
    }

    public async Task InitializeAsync()
    {
        if (SelectedAdapter is not null)
        {
            await StartServerOnAdapterAsync(SelectedAdapter);
        }
        else
        {
            StatusMessage = "No active Ethernet or Wi-Fi IPv4 adapter detected. Connect a network and press Refresh.";
        }
    }

    public void RefreshAdapters()
    {
        var previousIp = SelectedAdapter?.IpAddress.ToString() ?? _settings.PreferredAdapterIp;
        var active = _adapterService.GetActiveAdapters();

        _suppressAdapterRebind = true;
        try
        {
            Adapters.Clear();
            foreach (var adapter in active)
            {
                Adapters.Add(adapter);
            }

            SelectedAdapter = active.FirstOrDefault(a => a.IpAddress.ToString() == previousIp)
                ?? _adapterService.GetPreferredAdapter(active);
        }
        finally
        {
            _suppressAdapterRebind = false;
        }

        if (!IsSharing)
        {
            StatusMessage = Adapters.Count == 0
                ? "No active Ethernet or Wi-Fi IPv4 adapter detected."
                : $"Detected {Adapters.Count} active adapter(s). Preferred: {SelectedAdapter?.KindLabel}.";
        }
    }

    private async Task RebindAdapterAsync(NetworkAdapterInfo adapter)
    {
        StatusMessage = $"Switching adapter to {adapter.KindLabel} ({adapter.IpAddress})...";
        _mdns.Stop();
        await _server.StopAsync();
        await StartServerOnAdapterAsync(adapter);
    }

    private async Task StartServerOnAdapterAsync(NetworkAdapterInfo adapter)
    {
        try
        {
            int actualPort;
            try
            {
                actualPort = await _server.StartAsync(adapter.IpAddress, SessionSecurityService.DefaultPort);
            }
            catch
            {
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
                _storage.AppendLog($"mDNS start warning: {mdnsEx.Message}");
                StatusMessage = $"Active on {adapter.IpAddress}:{actualPort} (mDNS discovery unavailable).";
                return;
            }

            StatusMessage = $"Ready on {adapter.KindLabel} ({adapter.IpAddress}:{actualPort}). Zero internet calls.";
            _storage.AppendLog($"Server started on {adapter.IpAddress}:{actualPort}");
        }
        catch (Exception ex)
        {
            _storage.AppendLog($"Server start error: {ex.Message}");
            StatusMessage = $"Failed to start server on {adapter.IpAddress}: {ex.Message}";
        }
    }

    /// <summary>
    /// Prominent Red Power / Stop Session button action:
    /// Immediately cancels all active sessions and transfers, resets the 4-digit PIN,
    /// refreshes the URL and QR code, and keeps the desktop app running.
    /// </summary>
    public async Task PowerStopAndResetSessionAsync()
    {
        CancelAllPeerTransfers();
        DisconnectPeer();

        var snapshot = _sessionSecurity.ResetSession();
        ActiveDownloadTransfers.Clear();
        ActiveUploadTransfers.Clear();

        if (!IsSharing && SelectedAdapter is not null)
        {
            await StartServerOnAdapterAsync(SelectedAdapter);
            return;
        }

        ApplySnapshot(snapshot);
        StatusMessage = $"All sessions & transfers terminated. New PIN: {snapshot.Pin}. QR code refreshed.";
        _storage.AppendLog($"Power/Stop pressed: session reset, new epoch {snapshot.PairingUrl}");
    }

    public void ApplyStartupPaths(IEnumerable<string> paths)
    {
        AddSharedPaths(paths);
        // Automatically focus Upload tab (index 1) for Explorer "Send with SetuLAN".
        SelectedTabIndex = 1;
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
            ? $"Shared {added} item(s); rejected {rejected} disallowed file type(s)."
            : $"Shared {added} item(s) on the Upload tab.";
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

    public void CycleThemeMode()
    {
        bool currentlyNight = ThemeManager.ResolveIsNight(_settings.ThemeMode, DateTime.Now);
        _settings.ThemeMode = _settings.ThemeMode switch
        {
            ThemeMode.Auto => currentlyNight ? ThemeMode.Day : ThemeMode.Night,
            ThemeMode.Day => ThemeMode.Night,
            ThemeMode.Night => ThemeMode.Auto,
            _ => ThemeMode.Auto
        };

        _lastAppliedIsNight = ThemeManager.ResolveIsNight(_settings.ThemeMode, DateTime.Now);
        ThemeManager.ApplyTheme(_settings.Palette, _settings.ThemeMode);
        _storage.SaveSettings(_settings);
        OnPropertyChanged(nameof(ThemeToggleLabel));
    }

    public void TogglePalette()
    {
        _settings.Palette = _settings.Palette == ThemePalette.CoffeeLatte
            ? ThemePalette.SlateGray
            : ThemePalette.CoffeeLatte;

        _lastAppliedIsNight = ThemeManager.ResolveIsNight(_settings.ThemeMode, DateTime.Now);
        ThemeManager.ApplyTheme(_settings.Palette, _settings.ThemeMode);
        _storage.SaveSettings(_settings);
        OnPropertyChanged(nameof(PaletteLabel));
    }

    public void DeleteHistoryEntry(TransferHistoryEntry? entry, TransferDirection direction)
    {
        if (entry is null) return;
        // Strictly remove log entry ONLY — never delete the file on disk.
        if (direction == TransferDirection.Download)
            DownloadHistory.Remove(entry);
        else
            UploadHistory.Remove(entry);

        PersistHistory();
    }

    public void ClearHistory(TransferDirection direction)
    {
        if (direction == TransferDirection.Download)
            DownloadHistory.Clear();
        else
            UploadHistory.Clear();

        PersistHistory();
        StatusMessage = $"Cleared {(direction == TransferDirection.Download ? "Download" : "Upload")} history (files on disk untouched).";
    }

    public void RecordHistoryEntry(TransferHistoryEntry entry)
    {
        if (entry.Direction == TransferDirection.Download)
            DownloadHistory.Insert(0, entry);
        else
            UploadHistory.Insert(0, entry);

        PersistHistory();
    }

    private async Task PairWithSelectedPeerAsync()
    {
        var device = SelectedNearbyDevice;
        if (device is null)
        {
            PeerStatusMessage = "Select a discovered device from the Nearby Devices list first.";
            return;
        }

        PeerStatusMessage = $"Pairing with {device.Name}...";
        var result = await _peerClient.PairAsync(device, PeerPinInput, _peerTransferCts.Token);
        if (result.Kind == PairAttemptResultKind.Success && !string.IsNullOrEmpty(result.Token))
        {
            _pairedPeerDevice = device;
            _pairedPeerToken = result.Token;
            _peerCurrentFolderId = null;
            _peerBrowseSubPath = string.Empty;
            PeerPinInput = string.Empty;
            OnPropertyChanged(nameof(IsPeerConnected));
            OnPropertyChanged(nameof(PairedPeerLabel));
            OnPropertyChanged(nameof(PeerBrowseLocation));
            OnPropertyChanged(nameof(CanNavigateBackPeer));
            await RefreshPeerFilesAsync();
        }
        else
        {
            PeerStatusMessage = result.Message ?? "Pairing failed.";
        }
    }

    private void DisconnectPeer()
    {
        CancelAllPeerTransfers();
        _pairedPeerDevice = null;
        _pairedPeerToken = null;
        _peerCurrentFolderId = null;
        _peerBrowseSubPath = string.Empty;
        RemoteFiles.Clear();
        OnPropertyChanged(nameof(IsPeerConnected));
        OnPropertyChanged(nameof(PairedPeerLabel));
        OnPropertyChanged(nameof(PeerBrowseLocation));
        OnPropertyChanged(nameof(CanNavigateBackPeer));
        PeerStatusMessage = "Select a nearby SetuLAN device to browse & download files.";
    }

    private async Task RefreshPeerFilesAsync()
    {
        if (_pairedPeerDevice is null || string.IsNullOrEmpty(_pairedPeerToken)) return;

        try
        {
            IReadOnlyList<RemoteSharedFile> items = string.IsNullOrEmpty(_peerCurrentFolderId)
                ? await _peerClient.FetchFilesAsync(_pairedPeerDevice, _pairedPeerToken, _peerTransferCts.Token)
                : await _peerClient.BrowseFolderAsync(_pairedPeerDevice, _pairedPeerToken, _peerCurrentFolderId, _peerBrowseSubPath, _peerTransferCts.Token);

            RemoteFiles.Clear();
            foreach (var item in items) RemoteFiles.Add(item);
            PeerStatusMessage = items.Count == 0
                ? $"Connected to {_pairedPeerDevice.Name}. No files shared here."
                : $"Showing {items.Count} item(s) from {_pairedPeerDevice.Name}.";
            OnPropertyChanged(nameof(PeerBrowseLocation));
            OnPropertyChanged(nameof(CanNavigateBackPeer));
        }
        catch (Exception ex)
        {
            PeerStatusMessage = $"Unable to load files from {_pairedPeerDevice.Name}: {ex.Message}";
        }
    }

    private async Task OpenRemoteFolderAsync(RemoteSharedFile? folder)
    {
        if (folder is null || !folder.IsDirectory || _pairedPeerDevice is null || string.IsNullOrEmpty(_pairedPeerToken)) return;

        if (string.IsNullOrEmpty(_peerCurrentFolderId))
        {
            _peerCurrentFolderId = folder.Id;
            _peerBrowseSubPath = string.Empty;
        }
        else
        {
            _peerBrowseSubPath = folder.SubPath;
        }

        await RefreshPeerFilesAsync();
    }

    private async Task NavigateBackPeerAsync()
    {
        if (string.IsNullOrEmpty(_peerCurrentFolderId)) return;

        if (string.IsNullOrEmpty(_peerBrowseSubPath))
        {
            _peerCurrentFolderId = null;
        }
        else
        {
            int idx = _peerBrowseSubPath.LastIndexOf('/');
            _peerBrowseSubPath = idx >= 0 ? _peerBrowseSubPath[..idx] : string.Empty;
        }

        await RefreshPeerFilesAsync();
    }

    private async Task DownloadRemoteItemAsync(RemoteSharedFile? item)
    {
        if (item is null || _pairedPeerDevice is null || string.IsNullOrEmpty(_pairedPeerToken)) return;

        var device = _pairedPeerDevice;
        var token = _pairedPeerToken;
        var transferId = Guid.NewGuid().ToString("N");
        var targetId = string.IsNullOrEmpty(_peerCurrentFolderId) ? item.Id : _peerCurrentFolderId;
        var sub = string.IsNullOrEmpty(_peerCurrentFolderId) ? null : item.SubPath;

        UpsertActiveTransfer(new ActiveTransfer(transferId, item.Name, 0, item.SizeBytes, 0, device.Name, true));
        try
        {
            var (savedPath, bytes) = await _peerClient.DownloadToLocalAsync(
                device,
                token,
                targetId,
                item.Name,
                item.IsDirectory,
                sub,
                item.SizeBytes,
                (read, total, mbps) => _dispatcher.BeginInvoke(() =>
                    UpsertActiveTransfer(new ActiveTransfer(transferId, item.Name, read, total, mbps, device.Name, true))),
                _peerTransferCts.Token);

            RecordHistoryEntry(new TransferHistoryEntry(
                Id: Guid.NewGuid().ToString("D"),
                FileName: Path.GetFileName(savedPath),
                SizeBytes: bytes,
                PeerLabel: device.Name,
                Direction: TransferDirection.Download,
                CompletedAt: DateTimeOffset.UtcNow,
                Status: "Completed",
                LocalPath: savedPath));
            PeerStatusMessage = $"Downloaded {Path.GetFileName(savedPath)} to Downloads\\SetuLAN.";
        }
        catch (OperationCanceledException)
        {
            PeerStatusMessage = $"Cancelled download of {item.Name}.";
        }
        catch (Exception ex)
        {
            PeerStatusMessage = $"Download failed: {ex.Message}";
        }
        finally
        {
            RemoveActiveTransfer(transferId);
        }
    }

    private void LoadHistory()
    {
        var data = _storage.LoadHistory();
        foreach (var d in data.Downloads) DownloadHistory.Add(d);
        foreach (var u in data.Uploads) UploadHistory.Add(u);
    }

    private void PersistHistory()
    {
        _storage.SaveHistory(new TransferHistoryData
        {
            Downloads = DownloadHistory.ToList(),
            Uploads = UploadHistory.ToList()
        });
    }

    private void OnUiClockTick(object? sender, EventArgs e)
    {
        if (IsSharing)
        {
            var remaining = Math.Max(0, _sessionSecurity.GetRemainingAutoOffSeconds());
            AutoOffDisplay = $"{remaining / 60:D2}:{remaining % 60:D2}";
        }

        if (_settings.ThemeMode == ThemeMode.Auto)
        {
            bool shouldBeNight = ThemeManager.ResolveIsNight(_settings.ThemeMode, DateTime.Now);
            if (shouldBeNight != _lastAppliedIsNight)
            {
                _lastAppliedIsNight = shouldBeNight;
                ThemeManager.ApplyTheme(_settings.Palette, _settings.ThemeMode);
                OnPropertyChanged(nameof(ThemeToggleLabel));
            }
        }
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
        var target = transfer.IsIncoming ? ActiveDownloadTransfers : ActiveUploadTransfers;
        for (int i = 0; i < target.Count; i++)
        {
            if (target[i].Id == transfer.Id)
            {
                target[i] = transfer;
                return;
            }
        }
        target.Add(transfer);
    }

    private void RemoveActiveTransfer(string id)
    {
        var dl = ActiveDownloadTransfers.FirstOrDefault(t => t.Id == id);
        if (dl is not null) ActiveDownloadTransfers.Remove(dl);

        var ul = ActiveUploadTransfers.FirstOrDefault(t => t.Id == id);
        if (ul is not null) ActiveUploadTransfers.Remove(ul);
    }

    private void CancelAllPeerTransfers()
    {
        var old = _peerTransferCts;
        _peerTransferCts = new CancellationTokenSource();
        try { old.Cancel(); } catch { /* ignore */ }
        old.Dispose();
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
        if (_isDisposed) return;
        _isDisposed = true;

        _uiClock.Stop();
        CancelAllPeerTransfers();
        _sessionSecurity.StopSession();
        _mdns.Dispose();
        _peerClient.Dispose();
        _sessionSecurity.Dispose();
        await _server.DisposeAsync();
        _peerTransferCts.Dispose();
        PersistHistory();
        _storage.SaveSettings(_settings);
    }
}
