using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;
using Xunit;

namespace SetuLAN.Tests;

/// <summary>
/// Comprehensive functional QA and LAN security/penetration test suite covering:
/// 1. PIN pairing &amp; brute-force 429 lockout &amp; ResetSession()
/// 2. Unauthorized access (401) across every protected endpoint
/// 3. Path traversal &amp; strict UUID allow-list (no raw filesystem paths leaked)
/// 4. Malicious filenames &amp; disallowed extension rejection
/// 5. OWASP security headers on every response status
/// 6. Multi-chunk 64 KB streaming &amp; HTTP Range (206 / 416) &amp; zero-temp-file ZIP streaming
/// 7. 5-minute inactivity timer reset during active streaming &amp; non-destructive history controls
/// </summary>
public class LanSecurityAndQaTests : IAsyncLifetime
{
    private readonly DirectoryInfo _tempRoot;
    private readonly DirectoryInfo _sharedDir;
    private readonly DirectoryInfo _receiveDir;
    private readonly DirectoryInfo _storageDir;
    private DateTimeOffset _fakeNow;
    private readonly SessionSecurityService _security;
    private readonly LocalTransferServer _server;
    private readonly HttpClient _http;
    private int _port;
    private string _pin = string.Empty;
    private string _sharedFileId = string.Empty;
    private string _sharedFolderId = string.Empty;

    public LanSecurityAndQaTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("setulan_qa_sec_");
        _sharedDir = _tempRoot.CreateSubdirectory("shared");
        _receiveDir = _tempRoot.CreateSubdirectory("received");
        _storageDir = _tempRoot.CreateSubdirectory("storage");
        _fakeNow = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        _security = new SessionSecurityService(
            maxFailedAttempts: 5,
            lockoutDuration: TimeSpan.FromSeconds(30),
            inactivityTimeout: TimeSpan.FromMinutes(5),
            utcNow: () => _fakeNow);
        _server = new LocalTransferServer(_security, _receiveDir.FullName, "QAWin11PC");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task InitializeAsync()
    {
        var nested = _sharedDir.CreateSubdirectory("Docs");
        await File.WriteAllTextAsync(Path.Combine(_sharedDir.FullName, "readme.txt"), "safe root text", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(nested.FullName, "guide.txt"), "nested text", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(nested.FullName, "hidden_bad.exe"), "blocked", new UTF8Encoding(false));

        _sharedFileId = _security.RegisterSharedPath(Path.Combine(_sharedDir.FullName, "readme.txt"))!.Id;
        _sharedFolderId = _security.RegisterSharedPath(_sharedDir.FullName)!.Id;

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
        if (_tempRoot.Exists) _tempRoot.Delete(recursive: true);
    }

    private async Task<string> PairValidAsync()
    {
        var resp = await _http.PostAsJsonAsync("/api/pair", new { pin = _pin });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AssertStrictSecurityHeaders(resp);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.True(token!.Length >= 40, "Expected 256-bit base64url CSPRNG token.");
        return token;
    }

    private static void AssertStrictSecurityHeaders(HttpResponseMessage response)
    {
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());

        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("base-uri 'self'", csp);
        Assert.Contains("form-action 'self'", csp);
    }

    private void AssertNoRawPathsLeaked(string jsonPayload)
    {
        Assert.DoesNotContain(_sharedDir.FullName, jsonPayload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_tempRoot.FullName, jsonPayload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_receiveDir.FullName, jsonPayload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("C:\\", jsonPayload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("C:\\\\", jsonPayload, StringComparison.OrdinalIgnoreCase);
    }

    // 1. PIN Pairing, Brute-Force Lockout & ResetSession
    [Fact]
    public async Task PinPairing_LockoutAfter5WrongPinsAndResetInvalidatesOldTokensAndStreams()
    {
        // Valid PIN yields strong unique tokens
        var token1 = await PairValidAsync();
        Assert.True(_security.ValidateToken(token1));

        // ResetSession rotates PIN, invalidates old token, cancels active CTS, refreshes URL
        var oldUrl = _security.CurrentPairingUrl;
        var activeCts = _security.RegisterTransferCancellation(CancellationToken.None);
        var resetState = _security.ResetSession();
        Assert.True(activeCts.IsCancellationRequested);
        Assert.False(_security.ValidateToken(token1));
        Assert.Equal(4, resetState.Pin.Length);
        Assert.True(resetState.Pin.All(char.IsDigit));
        Assert.NotEqual(oldUrl, resetState.PairingUrl);
        _pin = resetState.Pin;

        // Old token is rejected with 401 over HTTP
        using var staleReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{_sharedFileId}");
        staleReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token1);
        var staleResp = await _http.SendAsync(staleReq);
        Assert.Equal(HttpStatusCode.Unauthorized, staleResp.StatusCode);
        AssertStrictSecurityHeaders(staleResp);

        // 5 consecutive wrong PINs trigger HTTP 429 lockout for 30s
        var wrongPin = _pin == "1234" ? "5678" : "1234";
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            var failResp = await _http.PostAsJsonAsync("/api/pair", new { pin = wrongPin });
            Assert.Equal(HttpStatusCode.Unauthorized, failResp.StatusCode);
            AssertStrictSecurityHeaders(failResp);
            using var doc = JsonDocument.Parse(await failResp.Content.ReadAsStringAsync());
            Assert.Equal(5 - attempt, doc.RootElement.GetProperty("attemptsRemaining").GetInt32());
        }

        var lockedResp = await _http.PostAsJsonAsync("/api/pair", new { pin = wrongPin });
        Assert.Equal(HttpStatusCode.TooManyRequests, lockedResp.StatusCode);
        Assert.Equal("30", lockedResp.Headers.GetValues("Retry-After").Single());
        AssertStrictSecurityHeaders(lockedResp);

        // Even the valid PIN is rejected during lockout
        var lockedValidResp = await _http.PostAsJsonAsync("/api/pair", new { pin = _pin });
        Assert.Equal(HttpStatusCode.TooManyRequests, lockedValidResp.StatusCode);
        AssertStrictSecurityHeaders(lockedValidResp);

        // Advancing clock past 30s unlocks pairing again
        _fakeNow = _fakeNow.AddSeconds(31);
        var unlockedToken = await PairValidAsync();
        Assert.NotEqual(token1, unlockedToken);
    }

    // 2. Unauthorized Access
    [Theory]
    [InlineData("GET", "/api/files")]
    [InlineData("GET", "/api/download/any-id")]
    [InlineData("GET", "/api/browse/any-folder")]
    [InlineData("GET", "/api/download-folder/any-folder")]
    [InlineData("POST", "/api/upload")]
    [InlineData("POST", "/api/heartbeat")]
    public async Task ProtectedEndpoints_WithoutOrWithInvalidToken_Return401WithSecurityHeaders(string method, string path)
    {
        // No token
        using var noAuthReq = new HttpRequestMessage(new HttpMethod(method), path);
        var noAuthResp = await _http.SendAsync(noAuthReq);
        Assert.Equal(HttpStatusCode.Unauthorized, noAuthResp.StatusCode);
        AssertStrictSecurityHeaders(noAuthResp);
        AssertNoRawPathsLeaked(await noAuthResp.Content.ReadAsStringAsync());

        // Bogus token
        using var badAuthReq = new HttpRequestMessage(new HttpMethod(method), path);
        badAuthReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "forged-invalid-token-12345");
        var badAuthResp = await _http.SendAsync(badAuthReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badAuthResp.StatusCode);
        AssertStrictSecurityHeaders(badAuthResp);
    }

    [Fact]
    public async Task Logout_RevokesActiveTokenImmediately()
    {
        var token = await PairValidAsync();

        using var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/logout");
        logoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var logoutResp = await _http.SendAsync(logoutReq);
        Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);
        AssertStrictSecurityHeaders(logoutResp);

        using var afterReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{_sharedFileId}");
        afterReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var afterResp = await _http.SendAsync(afterReq);
        Assert.Equal(HttpStatusCode.Unauthorized, afterResp.StatusCode);
    }

    // 3. Path Traversal & UUID Allow-List Enforcement
    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("..%2f..%2fWindows")]
    [InlineData("%2e%2e%2fsecret.txt")]
    [InlineData("%252e%252e%252fWindows")]
    [InlineData("C:\\Windows\\System32")]
    [InlineData("C%3A%5CWindows%5CSystem32")]
    public async Task TraversalPayloads_RejectedWith400AcrossBrowseDownloadAndZipEndpoints(string payload)
    {
        var token = await PairValidAsync();
        string[] paths =
        [
            $"/api/browse/{_sharedFolderId}?sub={payload}",
            $"/api/download/{_sharedFolderId}?sub={payload}",
            $"/api/download-folder/{_sharedFolderId}?sub={payload}"
        ];

        foreach (var path in paths)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var resp = await _http.SendAsync(req);
            Assert.True(
                resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden,
                $"Expected 400/403 for '{path}', got {(int)resp.StatusCode}");
            AssertStrictSecurityHeaders(resp);
            AssertNoRawPathsLeaked(await resp.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task RawWindowsPathAsId_RejectedAndNeverLeakedInAnyJsonResponse()
    {
        var token = await PairValidAsync();

        // Raw Windows path passed directly as UUID
        var rawPathEncoded = Uri.EscapeDataString(@"C:\Windows\System32\drivers\etc\hosts");
        using var directReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{rawPathEncoded}");
        directReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var directResp = await _http.SendAsync(directReq);
        Assert.Equal(HttpStatusCode.NotFound, directResp.StatusCode);
        AssertStrictSecurityHeaders(directResp);
        AssertNoRawPathsLeaked(await directResp.Content.ReadAsStringAsync());

        // Check /api/health, /api/files, and /api/browse JSON responses contain zero raw paths
        var healthJson = await _http.GetStringAsync("/api/health");
        AssertNoRawPathsLeaked(healthJson);

        using var filesReq = new HttpRequestMessage(HttpMethod.Get, "/api/files");
        filesReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var filesResp = await _http.SendAsync(filesReq);
        Assert.Equal(HttpStatusCode.OK, filesResp.StatusCode);
        AssertStrictSecurityHeaders(filesResp);
        AssertNoRawPathsLeaked(await filesResp.Content.ReadAsStringAsync());

        using var browseReq = new HttpRequestMessage(HttpMethod.Get, $"/api/browse/{_sharedFolderId}?sub=Docs");
        browseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var browseResp = await _http.SendAsync(browseReq);
        Assert.Equal(HttpStatusCode.OK, browseResp.StatusCode);
        AssertStrictSecurityHeaders(browseResp);
        var browseJson = await browseResp.Content.ReadAsStringAsync();
        AssertNoRawPathsLeaked(browseJson);
        Assert.Contains("guide.txt", browseJson);
        Assert.DoesNotContain("hidden_bad.exe", browseJson);
    }

    // 4. Malicious Filename & Disallowed Extension Filtering
    [Theory]
    [InlineData("malware.exe")]
    [InlineData("dropper.bat")]
    [InlineData("script.ps1")]
    [InlineData("macro.vbs")]
    [InlineData("runner.cmd")]
    [InlineData("UPPERCASE.EXE")]
    [InlineData("photo.jpg.exe")]
    [InlineData("..\\..\\evil.exe")]
    public async Task Upload_DisallowedExtensions_RejectedWith415AndNotSaved(string badFileName)
    {
        var token = await PairValidAsync();
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes("MZ-fake-binary"));
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png"); // spoofed MIME
        form.Add(fileContent, "file", badFileName);

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var resp = await _http.SendAsync(req);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, resp.StatusCode);
        AssertStrictSecurityHeaders(resp);
        AssertNoRawPathsLeaked(await resp.Content.ReadAsStringAsync());
        Assert.Empty(_receiveDir.GetFiles());
    }

    [Fact]
    public async Task Upload_MaliciousCharactersSanitizedAndMixedBatchFiltersExecutables()
    {
        var token = await PairValidAsync();

        // Build raw multipart payload to include literal ';', '<script>', null byte, and path separators
        const string boundary = "SetuLANTestBoundary9876";
        var rawBody =
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"file\"; filename=\"../../<script>alert(1)</script>my;note\0.txt\"\r\n" +
            "Content-Type: text/plain\r\n\r\n" +
            "sanitized-payload\r\n" +
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"file\"; filename=\"trojan.ps1\"\r\n" +
            "Content-Type: text/plain\r\n\r\n" +
            "Write-Host bad\r\n" +
            $"--{boundary}--\r\n";

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/upload")
        {
            Content = new StringContent(rawBody, Encoding.UTF8)
        };
        req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var resp = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AssertStrictSecurityHeaders(resp);

        var bodyJson = await resp.Content.ReadAsStringAsync();
        AssertNoRawPathsLeaked(bodyJson);
        using var doc = JsonDocument.Parse(bodyJson);
        Assert.Equal(1, doc.RootElement.GetProperty("uploaded").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("rejected").GetInt32());

        var saved = _receiveDir.GetFiles();
        var single = Assert.Single(saved);
        Assert.DoesNotContain("<script>", single.Name, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(";", single.Name, StringComparison.Ordinal);
        Assert.DoesNotContain("\0", single.Name, StringComparison.Ordinal);
        Assert.DoesNotContain("/", single.Name, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", single.Name, StringComparison.Ordinal);
        Assert.EndsWith(".txt", single.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sanitized-payload", await File.ReadAllTextAsync(single.FullName));
    }

    // 5. Security Headers on Portal & Health
    [Fact]
    public async Task PortalAndHealth_AlwaysIncludeStrictSecurityHeaders()
    {
        var portal = await _http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, portal.StatusCode);
        AssertStrictSecurityHeaders(portal);

        var health = await _http.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        AssertStrictSecurityHeaders(health);
    }

    // 6. Multi-Chunk 64 KB+ Streaming, HTTP Range (206 / 416) & Streaming ZIP
    [Fact]
    public async Task MultiChunkStreamingAndRange206_StreamsAccuratelyWithoutTempZipFiles()
    {
        Assert.InRange(LocalTransferServer.StreamBufferSize, 64 * 1024, 128 * 1024);

        // 512 KB deterministic binary payload (8 chunks at 64 KB)
        const int size = 512 * 1024;
        var expected = new byte[size];
        for (int i = 0; i < size; i++) expected[i] = (byte)(i % 251);

        var binPath = Path.Combine(_sharedDir.FullName, "large_payload.zip");
        await File.WriteAllBytesAsync(binPath, expected);
        var binId = _security.RegisterSharedPath(binPath)!.Id;
        var token = await PairValidAsync();

        // Incremental ResponseHeadersRead full stream
        using var fullReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{binId}");
        fullReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var fullResp = await _http.SendAsync(fullReq, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, fullResp.StatusCode);
        Assert.Equal("bytes", fullResp.Headers.AcceptRanges.Single());
        Assert.Equal(size, fullResp.Content.Headers.ContentLength);
        AssertStrictSecurityHeaders(fullResp);

        var received = new byte[size];
        int totalRead = 0;
        await using (var stream = await fullResp.Content.ReadAsStreamAsync())
        {
            var chunk = new byte[16 * 1024];
            int n;
            while ((n = await stream.ReadAsync(chunk)) > 0)
            {
                Buffer.BlockCopy(chunk, 0, received, totalRead, n);
                totalRead += n;
            }
        }
        Assert.Equal(size, totalRead);
        Assert.Equal(expected, received);

        // HTTP Range 206 across chunk boundary (65500..131099)
        const int rangeStart = 65_500;
        const int rangeEnd = 131_099;
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{binId}");
        rangeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        rangeReq.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);
        using var rangeResp = await _http.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        Assert.Equal($"bytes {rangeStart}-{rangeEnd}/{size}", rangeResp.Content.Headers.ContentRange?.ToString());
        AssertStrictSecurityHeaders(rangeResp);
        var slice = await rangeResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(expected.AsSpan(rangeStart, rangeEnd - rangeStart + 1).ToArray(), slice);

        // Unsatisfiable range -> 416
        using var badRangeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{binId}");
        badRangeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        badRangeReq.Headers.Range = new RangeHeaderValue(size + 10, size + 20);
        using var badRangeResp = await _http.SendAsync(badRangeReq);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, badRangeResp.StatusCode);
        AssertStrictSecurityHeaders(badRangeResp);

        // Streaming folder ZIP creates no temp zip on disk
        var zipsBefore = _tempRoot.GetFiles("*.zip", SearchOption.AllDirectories).Select(f => f.FullName).ToHashSet();
        using var zipReq = new HttpRequestMessage(HttpMethod.Get, $"/api/download-folder/{_sharedFolderId}");
        zipReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var zipResp = await _http.SendAsync(zipReq);
        Assert.Equal(HttpStatusCode.OK, zipResp.StatusCode);
        AssertStrictSecurityHeaders(zipResp);
        using (var zs = await zipResp.Content.ReadAsStreamAsync())
        using (var archive = new ZipArchive(zs, ZipArchiveMode.Read))
        {
            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("readme.txt", names);
            Assert.Contains("Docs/guide.txt", names);
            Assert.DoesNotContain(names, n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        }
        var zipsAfter = _tempRoot.GetFiles("*.zip", SearchOption.AllDirectories).Select(f => f.FullName).ToHashSet();
        Assert.Equal(zipsBefore, zipsAfter);
    }

    // 7. Inactivity Timer Reset on Active Streaming & History Controls
    [Fact]
    public async Task InactivityTimer_ResetsDuringLiveHttpStreamAndAutoStopsAfter5MinutesIdle()
    {
        var filePath = Path.Combine(_sharedDir.FullName, "stream_keepalive.txt");
        await File.WriteAllTextAsync(filePath, new string('K', 200_000), new UTF8Encoding(false));
        var fileId = _security.RegisterSharedPath(filePath)!.Id;
        var token = await PairValidAsync();

        // Advance to 4m50s idle (10 seconds left)
        _fakeNow = _fakeNow.AddMinutes(4).AddSeconds(50);
        Assert.InRange(_security.GetRemainingAutoOffSeconds(), 9, 11);

        // Stream file over HTTP -> chunks reset inactivity timer back to 5 minutes
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/download/{fileId}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        _ = await resp.Content.ReadAsByteArrayAsync();

        Assert.InRange(_security.GetRemainingAutoOffSeconds(), 295, 300);
        Assert.False(_security.CheckInactivityTimeout());
        Assert.True(_security.IsActive);

        // Now go idle past 5 minutes -> session auto-stops and token is revoked
        _fakeNow = _fakeNow.AddMinutes(5).AddSeconds(1);
        Assert.True(_security.CheckInactivityTimeout());
        Assert.False(_security.IsActive);
        Assert.False(_security.ValidateToken(token));
    }

    [Fact]
    public void HistoryControls_DeleteSingleAndClearAllNeverDeleteFilesOnDisk()
    {
        var dlFile1 = Path.Combine(_receiveDir.FullName, "keep_dl_1.txt");
        var dlFile2 = Path.Combine(_receiveDir.FullName, "keep_dl_2.txt");
        var ulFile1 = Path.Combine(_sharedDir.FullName, "keep_ul_1.txt");
        File.WriteAllText(dlFile1, "download 1");
        File.WriteAllText(dlFile2, "download 2");
        File.WriteAllText(ulFile1, "upload 1");

        var storage = new AppStorageService(_storageDir.FullName);
        var history = new TransferHistoryService(storage);

        var dlEntry1 = new TransferHistoryEntry("dl-1", "keep_dl_1.txt", 10, "Android", TransferDirection.Download, _fakeNow, LocalPath: dlFile1);
        var dlEntry2 = new TransferHistoryEntry("dl-2", "keep_dl_2.txt", 10, "Android", TransferDirection.Download, _fakeNow, LocalPath: dlFile2);
        var ulEntry1 = new TransferHistoryEntry("ul-1", "keep_ul_1.txt", 8, "Android", TransferDirection.Upload, _fakeNow, LocalPath: ulFile1);

        history.AddEntry(dlEntry1);
        history.AddEntry(dlEntry2);
        history.AddEntry(ulEntry1);

        // Individual delete removes ONLY that entry from log, leaves file on disk & other entries intact
        Assert.True(history.RemoveEntry(dlEntry1, TransferDirection.Download));
        Assert.Single(history.DownloadHistory);
        Assert.Equal("dl-2", history.DownloadHistory[0].Id);
        Assert.True(File.Exists(dlFile1));

        // Clear Download history removes Download log only, preserves Upload log & ALL disk files
        history.Clear(TransferDirection.Download);
        Assert.Empty(history.DownloadHistory);
        Assert.Single(history.UploadHistory);
        Assert.True(File.Exists(dlFile1));
        Assert.True(File.Exists(dlFile2));
        Assert.True(File.Exists(ulFile1));

        // Persisted state matches after reload
        var reloaded = new TransferHistoryService(storage);
        Assert.Empty(reloaded.DownloadHistory);
        Assert.Single(reloaded.UploadHistory);
        Assert.Equal("ul-1", reloaded.UploadHistory[0].Id);

        // Clear Upload history leaves file on disk untouched
        reloaded.Clear(TransferDirection.Upload);
        Assert.Empty(reloaded.UploadHistory);
        Assert.True(File.Exists(ulFile1));
    }
}
