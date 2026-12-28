using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Offline LAN HTTP client for pairing with a discovered SetuLAN Android or Windows peer,
/// browsing shared files/folders, and streaming downloads directly to Downloads\SetuLAN\.
/// </summary>
public sealed class PeerPairingClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _receiveDirectory;

    public PeerPairingClient(string? receiveDirectory = null, HttpMessageHandler? handler = null)
    {
        _receiveDirectory = string.IsNullOrWhiteSpace(receiveDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SetuLAN")
            : Path.GetFullPath(receiveDirectory);

        _http = handler is not null
            ? new HttpClient(handler)
            : new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<PairAttemptResult> PairAsync(NearbyDevice device, string pin, CancellationToken ct = default)
    {
        var cleanPin = new string((pin ?? string.Empty).Where(char.IsDigit).Take(4).ToArray());
        if (cleanPin.Length != 4)
        {
            return new PairAttemptResult(PairAttemptResultKind.InvalidPin, Message: "Enter a valid 4-digit PIN.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            var url = $"http://{device.Host}:{device.Port}/api/pair";
            using var resp = await _http.PostAsJsonAsync(url, new { pin = cleanPin }, timeoutCts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = string.IsNullOrWhiteSpace(body) ? null : JsonDocument.Parse(body);

            if (resp.IsSuccessStatusCode)
            {
                var token = doc?.RootElement.TryGetProperty("token", out var t) == true ? t.GetString() : null;
                var expires = doc?.RootElement.TryGetProperty("expiresInSeconds", out var exp) == true ? exp.GetInt32() : 300;
                return string.IsNullOrWhiteSpace(token)
                    ? new PairAttemptResult(PairAttemptResultKind.InvalidPin, Message: "Peer returned an empty token.")
                    : new PairAttemptResult(PairAttemptResultKind.Success, Token: token, ExpiresInSeconds: expires);
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = doc?.RootElement.TryGetProperty("retryAfterSeconds", out var r) == true ? r.GetInt32() : 30;
                var msg = doc?.RootElement.TryGetProperty("message", out var m) == true ? m.GetString() : $"Locked for {retry}s.";
                return new PairAttemptResult(PairAttemptResultKind.Locked, RetryAfterSeconds: retry, Message: msg);
            }

            var attempts = doc?.RootElement.TryGetProperty("attemptsRemaining", out var rem) == true ? rem.GetInt32() : 0;
            var errMsg = doc?.RootElement.TryGetProperty("message", out var em) == true ? em.GetString() : $"Pairing failed (HTTP {(int)resp.StatusCode}).";
            return new PairAttemptResult(PairAttemptResultKind.InvalidPin, AttemptsRemaining: attempts, Message: errMsg);
        }
        catch (Exception ex)
        {
            return new PairAttemptResult(PairAttemptResultKind.InvalidPin, Message: $"Cannot reach {device.Name}: {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<RemoteSharedFile>> FetchFilesAsync(NearbyDevice device, string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{device.Host}:{device.Port}/api/files");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("files", out var filesElem) || filesElem.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<RemoteSharedFile>();
        foreach (var obj in filesElem.EnumerateArray())
        {
            var id = obj.GetProperty("id").GetString() ?? string.Empty;
            var name = obj.TryGetProperty("name", out var n) ? n.GetString() ?? "Shared item" : "Shared item";
            var size = obj.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
            var category = obj.TryGetProperty("category", out var c) ? c.GetString() ?? "File" : "File";
            var isDir = obj.TryGetProperty("isDirectory", out var d) && d.GetBoolean();
            list.Add(new RemoteSharedFile(id, name, size, category, isDir));
        }
        return list;
    }

    public async Task<IReadOnlyList<RemoteSharedFile>> BrowseFolderAsync(
        NearbyDevice device,
        string token,
        string folderId,
        string? subPath,
        CancellationToken ct = default)
    {
        var qs = string.IsNullOrWhiteSpace(subPath) ? string.Empty : $"?sub={Uri.EscapeDataString(subPath)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{device.Host}:{device.Port}/api/browse/{Uri.EscapeDataString(folderId)}{qs}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("items", out var itemsElem) || itemsElem.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<RemoteSharedFile>();
        foreach (var obj in itemsElem.EnumerateArray())
        {
            var id = obj.TryGetProperty("id", out var i) ? i.GetString() ?? string.Empty : string.Empty;
            var name = obj.TryGetProperty("name", out var n) ? n.GetString() ?? "Item" : "Item";
            var size = obj.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
            var category = obj.TryGetProperty("category", out var c) ? c.GetString() ?? "File" : "File";
            var isDir = obj.TryGetProperty("isDirectory", out var d) && d.GetBoolean();
            var sub = obj.TryGetProperty("subPath", out var sp) ? sp.GetString() ?? string.Empty : string.Empty;
            list.Add(new RemoteSharedFile(id, name, size, category, isDir, sub));
        }
        return list;
    }

    public async Task<(string SavedPath, long BytesWritten)> DownloadToLocalAsync(
        NearbyDevice device,
        string token,
        string itemId,
        string displayName,
        bool isDirectory,
        string? subPath,
        long expectedSize,
        Action<long, long, double> onProgress,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(_receiveDirectory);
        var targetName = FileSecurityHelper.SanitizeFileName(isDirectory ? $"{displayName}.zip" : displayName);
        var destPath = FileSecurityHelper.GenerateUniqueDestinationPath(_receiveDirectory, targetName);

        var qs = string.IsNullOrWhiteSpace(subPath) ? string.Empty : $"?sub={Uri.EscapeDataString(subPath)}";
        var path = isDirectory
            ? $"/api/download-folder/{Uri.EscapeDataString(itemId)}{qs}"
            : $"/api/download/{Uri.EscapeDataString(itemId)}{qs}";

        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{device.Host}:{device.Port}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        bool succeeded = false;
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var total = resp.Content.Headers.ContentLength ?? expectedSize;
            var buffer = new byte[LocalTransferServer.StreamBufferSize];
            long written = 0;
            var started = DateTimeOffset.UtcNow;
            var lastReport = DateTimeOffset.MinValue;

            await using var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true);

            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                written += read;

                var now = DateTimeOffset.UtcNow;
                if ((now - lastReport).TotalMilliseconds >= 120)
                {
                    lastReport = now;
                    var sec = Math.Max(0.1, (now - started).TotalSeconds);
                    var mbps = (written / (1024.0 * 1024.0)) / sec;
                    onProgress(written, Math.Max(total, written), mbps);
                }
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
            var finalSec = Math.Max(0.1, (DateTimeOffset.UtcNow - started).TotalSeconds);
            onProgress(written, Math.Max(total, written), (written / (1024.0 * 1024.0)) / finalSec);
            succeeded = true;
            return (destPath, written);
        }
        finally
        {
            if (!succeeded && File.Exists(destPath))
            {
                try { File.Delete(destPath); } catch { /* ignore */ }
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
