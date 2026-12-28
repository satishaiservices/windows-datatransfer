using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using SetuLAN.Desktop.Services;
using Xunit;

namespace SetuLAN.Tests;

public class LocalTransferServerTests : IAsyncLifetime
{
    private readonly DirectoryInfo _tempRoot;
    private readonly DirectoryInfo _sharedDir;
    private readonly DirectoryInfo _receiveDir;
    private readonly SessionSecurityService _security;
    private readonly LocalTransferServer _server;
    private readonly HttpClient _http;
    private int _port;
    private string _pin = string.Empty;

    public LocalTransferServerTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("setulan_server_test_");
        _sharedDir = _tempRoot.CreateSubdirectory("shared");
        _receiveDir = _tempRoot.CreateSubdirectory("received");
        _security = new SessionSecurityService();
        _server = new LocalTransferServer(_security, _receiveDir.FullName, "TestWinPC");
        _http = new HttpClient();
    }

    public async Task InitializeAsync()
    {
        _port = await _server.StartAsync(IPAddress.Loopback, 0);
        var state = _security.StartSession(IPAddress.Loopback.ToString(), _port);
        _pin = state.Pin;
        _http.BaseAddress = new Uri($"http://127.0.0.1:{_port}");
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
        _security.Dispose();
        if (_tempRoot.Exists)
        {
            _tempRoot.Delete(recursive: true);
        }
    }

    private async Task<string> PairAsync()
    {
        var resp = await _http.PostAsJsonAsync("/api/pair", new { pin = _pin });
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task PortalRoot_ReturnsHtmlWithSecurityHeaders()
    {
        var resp = await _http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AssertSecurityHeaders(resp);
        var html = await resp.Content.ReadAsStringAsync();
        Assert.Contains("SetuLAN", html);
        Assert.Contains("/api/pair", html);
    }

    [Fact]
    public async Task PairEndpoint_Returns429OnFiveConsecutiveFailures()
    {
        var wrongPin = _pin == "0000" ? "9999" : "0000";
        for (int i = 0; i < 4; i++)
        {
            var r = await _http.PostAsJsonAsync("/api/pair", new { pin = wrongPin });
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            AssertSecurityHeaders(r);
        }

        var lockedResp = await _http.PostAsJsonAsync("/api/pair", new { pin = wrongPin });
        Assert.Equal(HttpStatusCode.TooManyRequests, lockedResp.StatusCode);
        Assert.True(lockedResp.Headers.Contains("Retry-After"));
        AssertSecurityHeaders(lockedResp);
    }

    [Fact]
    public async Task DownloadEndpoint_SupportsStreamingAndHttpRange206()
    {
        var filePath = Path.Combine(_sharedDir.FullName, "sample.txt");
        var content = new string('A', 70_000) + "END_MARKER";
        await File.WriteAllTextAsync(filePath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var shared = _security.RegisterSharedPath(filePath)!;
        var token = await PairAsync();

        using var fullReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{shared.Id}");
        fullReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var fullResp = await _http.SendAsync(fullReq);
        Assert.Equal(HttpStatusCode.OK, fullResp.StatusCode);
        AssertSecurityHeaders(fullResp);
        Assert.Equal(content, await fullResp.Content.ReadAsStringAsync());

        // Range request for the trailing END_MARKER
        var start = 70_000;
        var end = start + "END_MARKER".Length - 1;
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{shared.Id}");
        rangeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        rangeReq.Headers.Range = new RangeHeaderValue(start, end);
        var rangeResp = await _http.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        Assert.Equal("END_MARKER", await rangeResp.Content.ReadAsStringAsync());

        // Unsatisfiable range -> 416
        using var badRangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{shared.Id}");
        badRangeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        badRangeReq.Headers.Range = new RangeHeaderValue(999_999, 1_000_000);
        var badRangeResp = await _http.SendAsync(badRangeReq);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, badRangeResp.StatusCode);
    }

    [Fact]
    public async Task BrowseAndDownloadFolder_NeverExposePathsBlockTraversalAndStreamZip()
    {
        var nested = _sharedDir.CreateSubdirectory("nested");
        await File.WriteAllTextAsync(Path.Combine(_sharedDir.FullName, "root.txt"), "root-data");
        await File.WriteAllTextAsync(Path.Combine(nested.FullName, "inner.txt"), "inner-data");
        await File.WriteAllTextAsync(Path.Combine(nested.FullName, "blocked.exe"), "nope");

        var sharedFolder = _security.RegisterSharedPath(_sharedDir.FullName)!;
        var token = await PairAsync();

        // /api/files must not leak raw Windows path
        using var listReq = new HttpRequestMessage(HttpMethod.Get, "/api/files");
        listReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var listResp = await _http.SendAsync(listReq);
        var listJson = await listResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_sharedDir.FullName, listJson, StringComparison.OrdinalIgnoreCase);

        // Traversal blocked
        using var traversalReq = new HttpRequestMessage(HttpMethod.Get, $"/api/browse/{sharedFolder.Id}?sub=..%2f..%2fWindows");
        traversalReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var traversalResp = await _http.SendAsync(traversalReq);
        Assert.Equal(HttpStatusCode.BadRequest, traversalResp.StatusCode);

        // Valid browse
        using var browseReq = new HttpRequestMessage(HttpMethod.Get, $"/api/browse/{sharedFolder.Id}?sub=nested");
        browseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var browseResp = await _http.SendAsync(browseReq);
        Assert.Equal(HttpStatusCode.OK, browseResp.StatusCode);
        var browseJson = await browseResp.Content.ReadAsStringAsync();
        Assert.Contains("inner.txt", browseJson);
        Assert.DoesNotContain("blocked.exe", browseJson);

        // Streaming folder ZIP (no temp file on disk, excludes .exe)
        using var zipReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download-folder/{sharedFolder.Id}");
        zipReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var zipResp = await _http.SendAsync(zipReq);
        Assert.Equal(HttpStatusCode.OK, zipResp.StatusCode);
        Assert.Equal("application/zip", zipResp.Content.Headers.ContentType?.MediaType);
        AssertSecurityHeaders(zipResp);

        using var zipStream = await zipResp.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var entryNames = archive.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("root.txt", entryNames);
        Assert.Contains("nested/inner.txt", entryNames);
        Assert.DoesNotContain(entryNames, e => e.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UploadEndpoint_AllowsSafeTypesSanitizesNamesAndRejectsExecutables()
    {
        var token = await PairAsync();

        // Reject executable (.exe, .bat, .ps1, .vbs, .cmd)
        foreach (var blockedName in new[] { "a.exe", "b.bat", "c.ps1", "d.vbs", "e.cmd" })
        {
            using var form = new MultipartFormDataContent();
            var bytes = new ByteArrayContent(Encoding.UTF8.GetBytes("bad"));
            form.Add(bytes, "file", blockedName);

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = form };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var resp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, resp.StatusCode);
            AssertSecurityHeaders(resp);
        }

        // Upload valid .txt with unsafe script/path chars in filename
        using var okForm = new MultipartFormDataContent();
        okForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("hello setulan")), "file", "../../<script>x</script>note.txt");
        using var okReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = okForm };
        okReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var okResp = await _http.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        var savedFiles = _receiveDir.GetFiles();
        Assert.Single(savedFiles);
        Assert.Equal("note.txt", savedFiles[0].Name);
        Assert.Equal("hello setulan", await File.ReadAllTextAsync(savedFiles[0].FullName));
    }
}
