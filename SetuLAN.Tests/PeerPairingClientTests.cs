using System.Net;
using System.Text;
using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;
using Xunit;

namespace SetuLAN.Tests;

public class PeerPairingClientTests : IAsyncLifetime
{
    private readonly DirectoryInfo _tempRoot;
    private readonly DirectoryInfo _sharedDir;
    private readonly DirectoryInfo _clientReceiveDir;
    private readonly SessionSecurityService _security;
    private readonly LocalTransferServer _server;
    private readonly PeerPairingClient _client;
    private NearbyDevice _device = null!;
    private string _pin = string.Empty;

    public PeerPairingClientTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("setulan_peer_test_");
        _sharedDir = _tempRoot.CreateSubdirectory("shared");
        _clientReceiveDir = _tempRoot.CreateSubdirectory("client_dl");
        _security = new SessionSecurityService();
        _server = new LocalTransferServer(_security, _tempRoot.CreateSubdirectory("server_rx").FullName, "HostPC");
        _client = new PeerPairingClient(_clientReceiveDir.FullName);
    }

    public async Task InitializeAsync()
    {
        var port = await _server.StartAsync(IPAddress.Loopback, 0);
        var state = _security.StartSession(IPAddress.Loopback.ToString(), port);
        _pin = state.Pin;
        _device = new NearbyDevice
        {
            Id = "SetuLAN-HostPC",
            Name = "HostPC",
            Host = "127.0.0.1",
            Port = port,
            Platform = "Windows"
        };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        _security.Dispose();
        if (_tempRoot.Exists) _tempRoot.Delete(recursive: true);
    }

    [Fact]
    public async Task PairListBrowseAndDownload_WorksEndToEnd()
    {
        var sub = _sharedDir.CreateSubdirectory("Docs");
        var filePath = Path.Combine(sub.FullName, "hello.txt");
        await File.WriteAllTextAsync(filePath, "SetuLAN peer payload", new UTF8Encoding(false));
        _security.RegisterSharedPath(_sharedDir.FullName);

        var pair = await _client.PairAsync(_device, _pin);
        Assert.Equal(PairAttemptResultKind.Success, pair.Kind);
        Assert.False(string.IsNullOrWhiteSpace(pair.Token));

        var rootItems = await _client.FetchFilesAsync(_device, pair.Token!);
        var folder = Assert.Single(rootItems);
        Assert.True(folder.IsDirectory);

        var docsListing = await _client.BrowseFolderAsync(_device, pair.Token!, folder.Id, "Docs");
        var file = Assert.Single(docsListing);
        Assert.Equal("hello.txt", file.Name);

        bool progressReported = false;
        var (savedPath, bytes) = await _client.DownloadToLocalAsync(
            _device, pair.Token!, folder.Id, file.Name, false, file.SubPath, file.SizeBytes,
            (_, _, _) => progressReported = true);

        Assert.True(File.Exists(savedPath));
        Assert.True(progressReported);
        Assert.Equal("SetuLAN peer payload".Length, bytes);
        Assert.Equal("SetuLAN peer payload", await File.ReadAllTextAsync(savedPath));
    }
}
