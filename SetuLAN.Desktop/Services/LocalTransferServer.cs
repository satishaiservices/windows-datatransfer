using System.IO;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Embedded Kestrel local transfer HTTP server bound strictly to the chosen LAN/Ethernet IPv4 adapter.
/// - Fixed 64 KB chunked streaming with HTTP Range (206 / 416) and zero full-file RAM buffering
/// - OWASP-aligned security headers on every response
/// - Strict UUID allow-list, traversal guards, and executable upload rejection
/// - On-the-fly streaming ZipArchive over System.IO.Pipelines.Pipe (no temp zip file on disk)
/// - Lightweight offline browser portal at `/`
/// </summary>
public sealed class LocalTransferServer : IAsyncDisposable
{
    public const int StreamBufferSize = 64 * 1024; // Fixed 64 KB chunks
    private const long MaxUploadRequestBodyBytes = 100L * 1024L * 1024L * 1024L; // 100 GiB safety ceiling

    private readonly SessionSecurityService _sessionSecurity;
    private readonly string _receiveDirectory;
    private readonly string _deviceName;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private WebApplication? _app;
    private IPAddress? _boundAddress;
    private int _boundPort;

    public event Action<ReceivedFile>? FileReceived;
    public event Action<TransferHistoryEntry>? FileSent;
    public event Action<ActiveTransfer>? TransferProgress;
    public event Action<string>? TransferCompleted;
    public event Action<int>? ActiveOutgoingDelta;

    public bool IsRunning => _app is not null;
    public IPAddress? BoundAddress => _boundAddress;
    public int BoundPort => _boundPort;
    public string ReceiveDirectory => _receiveDirectory;

    public LocalTransferServer(
        SessionSecurityService sessionSecurity,
        string? receiveDirectory = null,
        string? deviceName = null)
    {
        _sessionSecurity = sessionSecurity;
        _receiveDirectory = string.IsNullOrWhiteSpace(receiveDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SetuLAN")
            : Path.GetFullPath(receiveDirectory);
        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
    }

    public async Task<int> StartAsync(IPAddress bindAddress, int port = SessionSecurityService.DefaultPort, CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
            Directory.CreateDirectory(_receiveDirectory);

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();

            builder.WebHost.UseKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = MaxUploadRequestBodyBytes;
                options.Listen(bindAddress, port);
            });

            var app = builder.Build();

            // Security headers on EVERY response (including errors and static portal)
            app.Use(async (context, next) =>
            {
                var headers = context.Response.Headers;
                headers["X-Frame-Options"] = "DENY";
                headers["X-Content-Type-Options"] = "nosniff";
                headers["Referrer-Policy"] = "no-referrer";
                headers["Content-Security-Policy"] = WebPortalHtml.StrictCsp;
                await next().ConfigureAwait(false);
            });

            app.MapGet("/", HandlePortalAsync);
            app.MapGet("/api/health", HandleHealthAsync);
            app.MapPost("/api/pair", HandlePairAsync);
            app.MapPost("/api/logout", HandleLogoutAsync);
            app.MapPost("/api/heartbeat", HandleHeartbeatAsync);
            app.MapGet("/api/files", HandleListFilesAsync);
            app.MapGet("/api/browse/{folderId}", HandleBrowseAsync);
            app.MapGet("/api/download/{id}", HandleDownloadAsync);
            app.MapGet("/api/download-folder/{folderId}", HandleDownloadFolderAsync);
            app.MapPost("/api/upload", HandleUploadAsync);

            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            var actualPort = ResolveBoundPort(app, port);
            _app = app;
            _boundAddress = bindAddress;
            _boundPort = actualPort;
            return actualPort;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        var existing = _app;
        _app = null;
        _boundAddress = null;
        _boundPort = 0;

        if (existing is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await existing.StopAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort shutdown.
            }
            await existing.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static int ResolveBoundPort(WebApplication app, int fallbackPort)
    {
        var address = app.Urls.FirstOrDefault();
        if (!string.IsNullOrEmpty(address) && Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            return uri.Port;
        }
        return fallbackPort;
    }

    private static Task HandlePortalAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "text/html; charset=utf-8";
        return ctx.Response.WriteAsync(WebPortalHtml.Render(), ctx.RequestAborted);
    }

    private static Task HandleHealthAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        return ctx.Response.WriteAsJsonAsync(new
        {
            app = "SetuLAN",
            status = "active",
            version = "1.0.0",
            platform = "windows"
        }, cancellationToken: ctx.RequestAborted);
    }

    private async Task HandlePairAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var clientKey = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        string? providedPin = null;
        try
        {
            if (ctx.Request.ContentLength is null or (> 0 and <= 4096))
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("pin", out var pinElement))
                {
                    providedPin = pinElement.ValueKind == JsonValueKind.String
                        ? pinElement.GetString()
                        : pinElement.ToString();
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to header check / invalid PIN.
        }

        if (string.IsNullOrWhiteSpace(providedPin))
        {
            providedPin = ctx.Request.Headers["X-SetuLAN-PIN"].FirstOrDefault();
        }

        var result = _sessionSecurity.AttemptPair(clientKey, providedPin);
        switch (result.Kind)
        {
            case PairAttemptResultKind.Success:
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    token = result.Token,
                    expiresInSeconds = result.ExpiresInSeconds,
                    device = _deviceName
                }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
                break;

            case PairAttemptResultKind.Locked:
                ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                ctx.Response.Headers.RetryAfter = result.RetryAfterSeconds.ToString();
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = "locked",
                    message = result.Message,
                    retryAfterSeconds = result.RetryAfterSeconds
                }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
                break;

            case PairAttemptResultKind.SessionInactive:
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = "session_inactive",
                    message = result.Message
                }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
                break;

            default:
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = "invalid_pin",
                    message = result.Message,
                    attemptsRemaining = result.AttemptsRemaining
                }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
                break;
        }
    }

    private Task HandleLogoutAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        _sessionSecurity.RevokeToken(ExtractToken(ctx));
        return ctx.Response.WriteAsJsonAsync(new { status = "logged_out" }, cancellationToken: ctx.RequestAborted);
    }

    private async Task HandleHeartbeatAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!await EnsureAuthorizedAsync(ctx).ConfigureAwait(false)) return;
        _sessionSecurity.TouchActivity();
        await ctx.Response.WriteAsJsonAsync(new
        {
            status = "alive",
            remainingSeconds = _sessionSecurity.GetRemainingAutoOffSeconds()
        }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleListFilesAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!await EnsureAuthorizedAsync(ctx).ConfigureAwait(false)) return;
        _sessionSecurity.TouchActivity();

        var files = _sessionSecurity.GetSharedItems().Select(item => new
        {
            id = item.Id,
            name = item.DisplayName,
            size = item.SizeBytes,
            category = item.Category.ToDisplayLabel(),
            isDirectory = item.IsDirectory
        }).ToList();

        await ctx.Response.WriteAsJsonAsync(new { files }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleBrowseAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!await EnsureAuthorizedAsync(ctx).ConfigureAwait(false)) return;
        _sessionSecurity.TouchActivity();

        var folderId = ctx.Request.RouteValues["folderId"]?.ToString();
        var sharedFolder = _sessionSecurity.TryGetSharedItem(folderId);
        if (sharedFolder is null || !sharedFolder.IsDirectory)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "not_found", message = "Shared folder not found." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var rawSub = ctx.Request.Query["sub"].FirstOrDefault();
        var safeSegments = FileSecurityHelper.SanitizeRelativeSubPath(rawSub);
        if (safeSegments is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { error = "invalid_path", message = "Invalid subfolder path." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var resolvedDir = FileSecurityHelper.ResolveSafeChildPath(sharedFolder.LocalPath, safeSegments);
        if (resolvedDir is null || !Directory.Exists(resolvedDir) || FileSecurityHelper.IsReparsePoint(resolvedDir))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "not_found", message = "Subfolder not found." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var normalizedSub = string.Join('/', safeSegments);
        var entries = new List<object>();

        try
        {
            var dirInfo = new DirectoryInfo(resolvedDir);
            var children = dirInfo.EnumerateFileSystemInfos()
                .Where(info => !FileSecurityHelper.IsReparsePoint(info.FullName))
                .OrderByDescending(info => info is DirectoryInfo)
                .ThenBy(info => info.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var child in children)
            {
                bool isDir = child is DirectoryInfo;
                var category = FileSecurityHelper.ResolveAllowedCategory(child.Name, isDirectory: isDir);
                if (category is null) continue;

                var childSub = string.IsNullOrEmpty(normalizedSub) ? child.Name : $"{normalizedSub}/{child.Name}";
                long size = isDir ? 0 : ((FileInfo)child).Length;
                entries.Add(new
                {
                    id = child.Name,
                    name = child.Name,
                    size,
                    category = category.Value.ToDisplayLabel(),
                    isDirectory = isDir,
                    subPath = childSub
                });
            }
        }
        catch (UnauthorizedAccessException)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "access_denied", message = "Cannot read folder contents." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        await ctx.Response.WriteAsJsonAsync(new
        {
            folderId = sharedFolder.Id,
            folderName = sharedFolder.DisplayName,
            subPath = normalizedSub,
            items = entries
        }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleDownloadAsync(HttpContext ctx)
    {
        if (!await EnsureAuthorizedAsync(ctx).ConfigureAwait(false)) return;
        _sessionSecurity.TouchActivity();

        var id = ctx.Request.RouteValues["id"]?.ToString();
        var sharedItem = _sessionSecurity.TryGetSharedItem(id);
        if (sharedItem is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "not_found", message = "Shared file not found." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        string targetPath;
        string displayName;
        string mimeType;

        if (!sharedItem.IsDirectory)
        {
            targetPath = sharedItem.LocalPath;
            displayName = sharedItem.DisplayName;
            mimeType = sharedItem.MimeType;
        }
        else
        {
            var rawSub = ctx.Request.Query["sub"].FirstOrDefault();
            var safeSegments = FileSecurityHelper.SanitizeRelativeSubPath(rawSub);
            if (safeSegments is null || safeSegments.Length == 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { error = "bad_request", message = "Use /api/download-folder/{id} for folders." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
                return;
            }

            var resolved = FileSecurityHelper.ResolveSafeChildPath(sharedItem.LocalPath, safeSegments);
            if (resolved is null || !File.Exists(resolved) || FileSecurityHelper.IsReparsePoint(resolved))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsJsonAsync(new { error = "not_found", message = "File not found inside shared folder." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
                return;
            }

            var category = FileSecurityHelper.ResolveAllowedCategory(Path.GetFileName(resolved));
            if (category is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                await ctx.Response.WriteAsJsonAsync(new { error = "unsupported_type", message = "File type is not allowed." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
                return;
            }

            targetPath = resolved;
            displayName = Path.GetFileName(resolved);
            mimeType = FileSecurityHelper.GetMimeTypeForFile(displayName, category.Value);
        }

        if (!File.Exists(targetPath))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "not_found", message = "File no longer exists." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var fileInfo = new FileInfo(targetPath);
        var totalSize = fileInfo.Length;
        var rangeHeader = ctx.Request.Headers.Range.FirstOrDefault();
        var parsedRange = FileSecurityHelper.ParseByteRange(rangeHeader, totalSize);

        if (parsedRange is not null && parsedRange.Start < 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            ctx.Response.Headers.ContentRange = $"bytes */{totalSize}";
            await ctx.Response.WriteAsJsonAsync(new { error = "range_not_satisfiable" }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var startOffset = parsedRange?.Start ?? 0;
        var bytesToSend = parsedRange?.ContentLength ?? totalSize;

        ctx.Response.StatusCode = parsedRange is not null ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        ctx.Response.ContentType = mimeType;
        ctx.Response.Headers.AcceptRanges = "bytes";
        ctx.Response.Headers.ContentDisposition = FileSecurityHelper.BuildContentDispositionAttachment(displayName);
        ctx.Response.Headers.ContentLength = bytesToSend;
        if (parsedRange is not null)
        {
            ctx.Response.Headers.ContentRange = $"bytes {parsedRange.Start}-{parsedRange.EndInclusive}/{totalSize}";
        }

        using var linkedCts = _sessionSecurity.RegisterTransferCancellation(ctx.RequestAborted);
        var transferId = Guid.NewGuid().ToString("N");
        var peerLabel = ctx.Connection.RemoteIpAddress?.ToString() ?? "LAN Peer";
        var startTime = DateTimeOffset.UtcNow;
        var lastReport = DateTimeOffset.MinValue;
        long sentBytes = 0;
        bool completed = false;
        ActiveOutgoingDelta?.Invoke(+1);
        try
        {
            TransferProgress?.Invoke(new ActiveTransfer(transferId, displayName, 0, bytesToSend, 0, peerLabel, false));

            await using var fileStream = new FileStream(
                targetPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: StreamBufferSize,
                useAsync: true);

            if (startOffset > 0)
            {
                fileStream.Seek(startOffset, SeekOrigin.Begin);
            }

            var buffer = new byte[StreamBufferSize];
            long remaining = bytesToSend;
            while (remaining > 0)
            {
                linkedCts.Token.ThrowIfCancellationRequested();
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await fileStream.ReadAsync(buffer.AsMemory(0, toRead), linkedCts.Token).ConfigureAwait(false);
                if (read <= 0) break;

                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token).ConfigureAwait(false);
                remaining -= read;
                sentBytes += read;
                _sessionSecurity.TouchActivity();

                var now = DateTimeOffset.UtcNow;
                if ((now - lastReport).TotalMilliseconds >= 120)
                {
                    lastReport = now;
                    var sec = Math.Max(0.1, (now - startTime).TotalSeconds);
                    var speedMb = (sentBytes / (1024.0 * 1024.0)) / sec;
                    TransferProgress?.Invoke(new ActiveTransfer(transferId, displayName, sentBytes, bytesToSend, speedMb, peerLabel, false));
                }
            }

            await ctx.Response.Body.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            completed = true;
            FileSent?.Invoke(new TransferHistoryEntry(
                Id: Guid.NewGuid().ToString("D"),
                FileName: displayName,
                SizeBytes: sentBytes,
                PeerLabel: peerLabel,
                Direction: TransferDirection.Upload,
                CompletedAt: DateTimeOffset.UtcNow,
                Status: "Completed",
                LocalPath: targetPath));
        }
        catch (OperationCanceledException)
        {
            // Session reset or client aborted mid-stream.
        }
        finally
        {
            _ = completed;
            TransferCompleted?.Invoke(transferId);
            ActiveOutgoingDelta?.Invoke(-1);
            _sessionSecurity.UnregisterTransferCancellation(linkedCts);
        }
    }

    private async Task HandleDownloadFolderAsync(HttpContext ctx)
    {
        if (!await EnsureAuthorizedAsync(ctx).ConfigureAwait(false)) return;
        _sessionSecurity.TouchActivity();

        var folderId = ctx.Request.RouteValues["folderId"]?.ToString();
        var sharedFolder = _sessionSecurity.TryGetSharedItem(folderId);
        if (sharedFolder is null || !sharedFolder.IsDirectory)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "not_found", message = "Shared folder not found." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var rawSub = ctx.Request.Query["sub"].FirstOrDefault();
        var safeSegments = FileSecurityHelper.SanitizeRelativeSubPath(rawSub);
        if (safeSegments is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { error = "invalid_path", message = "Invalid subfolder path." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var targetFolder = FileSecurityHelper.ResolveSafeChildPath(sharedFolder.LocalPath, safeSegments);
        if (targetFolder is null || !Directory.Exists(targetFolder) || FileSecurityHelper.IsReparsePoint(targetFolder))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "not_found", message = "Folder not found." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var zipName = FileSecurityHelper.SanitizeFileName(new DirectoryInfo(targetFolder).Name + ".zip", "SetuLAN_Folder.zip");
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "application/zip";
        ctx.Response.Headers.ContentDisposition = FileSecurityHelper.BuildContentDispositionAttachment(zipName);

        using var linkedCts = _sessionSecurity.RegisterTransferCancellation(ctx.RequestAborted);
        var transferId = Guid.NewGuid().ToString("N");
        var peerLabel = ctx.Connection.RemoteIpAddress?.ToString() ?? "LAN Peer";
        ActiveOutgoingDelta?.Invoke(+1);
        try
        {
            TransferProgress?.Invoke(new ActiveTransfer(transferId, zipName, 0, 0, 0, peerLabel, false));

            // Pipe bounds memory to ~128 KB with zero temp file on disk and fully async Kestrel response writes.
            var pipe = new Pipe(new PipeOptions(
                pauseWriterThreshold: StreamBufferSize * 2,
                resumeWriterThreshold: StreamBufferSize,
                minimumSegmentSize: StreamBufferSize));

            var writerTask = Task.Run(() =>
            {
                Exception? writeError = null;
                try
                {
                    using var pipeWriteStream = pipe.Writer.AsStream(leaveOpen: false);
                    using var archive = new ZipArchive(pipeWriteStream, ZipArchiveMode.Create, leaveOpen: true);
                    WriteDirectoryToZip(targetFolder, string.Empty, archive, linkedCts.Token);
                }
                catch (Exception ex)
                {
                    writeError = ex;
                }
                finally
                {
                    pipe.Writer.Complete(writeError);
                }
            }, linkedCts.Token);

            var readerTask = pipe.Reader.CopyToAsync(ctx.Response.Body, linkedCts.Token);
            await Task.WhenAll(writerTask, readerTask).ConfigureAwait(false);
            await ctx.Response.Body.FlushAsync(linkedCts.Token).ConfigureAwait(false);

            FileSent?.Invoke(new TransferHistoryEntry(
                Id: Guid.NewGuid().ToString("D"),
                FileName: zipName,
                SizeBytes: 0,
                PeerLabel: peerLabel,
                Direction: TransferDirection.Upload,
                CompletedAt: DateTimeOffset.UtcNow,
                Status: "Completed (ZIP Stream)",
                LocalPath: targetFolder));
        }
        catch (OperationCanceledException)
        {
            // Session reset or client disconnected mid-ZIP stream.
        }
        finally
        {
            TransferCompleted?.Invoke(transferId);
            ActiveOutgoingDelta?.Invoke(-1);
            _sessionSecurity.UnregisterTransferCancellation(linkedCts);
        }
    }

    private void WriteDirectoryToZip(string directoryPath, string relativePrefix, ZipArchive archive, CancellationToken ct)
    {
        var dirInfo = new DirectoryInfo(directoryPath);
        foreach (var entry in dirInfo.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (FileSecurityHelper.IsReparsePoint(entry.FullName)) continue;

            var safeSegment = FileSecurityHelper.SanitizeZipEntryName(entry.Name);
            var entryPath = string.IsNullOrEmpty(relativePrefix) ? safeSegment : $"{relativePrefix}/{safeSegment}";

            if (entry is DirectoryInfo subDir)
            {
                WriteDirectoryToZip(subDir.FullName, entryPath, archive, ct);
            }
            else if (entry is FileInfo fileInfo)
            {
                var category = FileSecurityHelper.ResolveAllowedCategory(fileInfo.Name);
                if (category is null) continue;

                var level = category.Value is AllowedFileCategory.Text or AllowedFileCategory.Pdf
                    ? CompressionLevel.Fastest
                    : CompressionLevel.NoCompression;

                var zipEntry = archive.CreateEntry(entryPath, level);
                using var entryStream = zipEntry.Open();
                using var inputStream = new FileStream(
                    fileInfo.FullName,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: StreamBufferSize,
                    useAsync: false);

                var buffer = new byte[StreamBufferSize];
                int read;
                while ((read = inputStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    entryStream.Write(buffer, 0, read);
                    _sessionSecurity.TouchActivity();
                }
            }
        }
    }

    private async Task HandleUploadAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!await EnsureAuthorizedAsync(ctx).ConfigureAwait(false)) return;
        _sessionSecurity.TouchActivity();

        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { error = "bad_request", message = "Expected multipart/form-data upload." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { error = "bad_request", message = "Missing multipart boundary." }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        Directory.CreateDirectory(_receiveDirectory);
        var senderLabel = ctx.Connection.RemoteIpAddress?.ToString() ?? "LAN Peer";
        var declaredTotal = ctx.Request.ContentLength ?? 0;

        int uploadedCount = 0;
        int rejectedCount = 0;
        var uploadedNames = new List<string>();
        var rejectedNames = new List<string>();

        using var linkedCts = _sessionSecurity.RegisterTransferCancellation(ctx.RequestAborted);
        var reader = new MultipartReader(boundary, ctx.Request.Body)
        {
            HeadersLengthLimit = 16 * 1024,
            BodyLengthLimit = MaxUploadRequestBodyBytes
        };

        try
        {
            while (await reader.ReadNextSectionAsync(linkedCts.Token).ConfigureAwait(false) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var contentDisposition))
                    continue;

                if (!contentDisposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase) ||
                    (string.IsNullOrEmpty(contentDisposition.FileName.Value) && string.IsNullOrEmpty(contentDisposition.FileNameStar.Value)))
                    continue;

                var rawFileName = HeaderUtilities.RemoveQuotes(
                    contentDisposition.FileNameStar.HasValue ? contentDisposition.FileNameStar : contentDisposition.FileName).Value;

                if (string.IsNullOrWhiteSpace(rawFileName))
                {
                    rejectedCount++;
                    continue;
                }

                // Reject explicitly dangerous extensions (.exe, .bat, .ps1, .vbs, .cmd) BEFORE sanitizing
                if (FileSecurityHelper.IsExplicitlyBlockedExtension(rawFileName))
                {
                    rejectedCount++;
                    rejectedNames.Add(FileSecurityHelper.SanitizeFileName(rawFileName, "blocked_file"));
                    continue;
                }

                var sanitizedName = FileSecurityHelper.SanitizeFileName(rawFileName, "received_file");
                var category = FileSecurityHelper.ResolveAllowedCategory(sanitizedName, section.ContentType);
                if (category is null)
                {
                    rejectedCount++;
                    rejectedNames.Add(sanitizedName);
                    continue;
                }

                var destPath = FileSecurityHelper.GenerateUniqueDestinationPath(_receiveDirectory, sanitizedName);
                var transferId = Guid.NewGuid().ToString("N");
                var startTime = DateTimeOffset.UtcNow;
                var lastReport = DateTimeOffset.MinValue;
                long writtenBytes = 0;
                bool completed = false;

                try
                {
                    TransferProgress?.Invoke(new ActiveTransfer(transferId, sanitizedName, 0, declaredTotal, 0, senderLabel, true));

                    await using (var output = new FileStream(
                        destPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: StreamBufferSize,
                        useAsync: true))
                    {
                        var buffer = new byte[StreamBufferSize];
                        int read;
                        while ((read = await section.Body.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false)) > 0)
                        {
                            linkedCts.Token.ThrowIfCancellationRequested();
                            await output.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token).ConfigureAwait(false);
                            writtenBytes += read;
                            _sessionSecurity.TouchActivity();

                            var now = DateTimeOffset.UtcNow;
                            if ((now - lastReport).TotalMilliseconds >= 150)
                            {
                                lastReport = now;
                                var elapsedSec = Math.Max(0.1, (now - startTime).TotalSeconds);
                                var speedMb = (writtenBytes / (1024.0 * 1024.0)) / elapsedSec;
                                TransferProgress?.Invoke(new ActiveTransfer(
                                    transferId, sanitizedName, writtenBytes, Math.Max(declaredTotal, writtenBytes), speedMb, senderLabel, true));
                            }
                        }

                        await output.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                    }

                    completed = true;
                    uploadedCount++;
                    uploadedNames.Add(Path.GetFileName(destPath));
                    FileReceived?.Invoke(new ReceivedFile(
                        Id: Guid.NewGuid().ToString("D"),
                        DisplayName: Path.GetFileName(destPath),
                        SavedPath: destPath,
                        SizeBytes: writtenBytes,
                        Category: category.Value,
                        ReceivedAt: DateTimeOffset.UtcNow));
                }
                finally
                {
                    TransferCompleted?.Invoke(transferId);
                    if (!completed && File.Exists(destPath))
                    {
                        try { File.Delete(destPath); } catch { /* ignore cleanup failure */ }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _sessionSecurity.UnregisterTransferCancellation(linkedCts);
        }

        if (uploadedCount > 0)
        {
            var message = rejectedCount > 0
                ? $"Uploaded {uploadedCount} file(s); rejected {rejectedCount} disallowed file(s)."
                : $"Uploaded {uploadedCount} file(s) to Downloads\\SetuLAN.";
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsJsonAsync(new
            {
                uploaded = uploadedCount,
                rejected = rejectedCount,
                files = uploadedNames,
                rejectedFiles = rejectedNames,
                message
            }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
        }
        else if (rejectedCount > 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            await ctx.Response.WriteAsJsonAsync(new
            {
                error = "unsupported_type",
                rejected = rejectedCount,
                rejectedFiles = rejectedNames,
                message = "Only Photos, Videos, PDF, APK, ZIP, and .txt files are allowed. Executables (.exe, .bat, .ps1, .vbs, .cmd) are blocked."
            }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
        }
        else
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new
            {
                error = "no_files",
                message = "No valid files received."
            }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
        }
    }

    private async Task<bool> EnsureAuthorizedAsync(HttpContext ctx)
    {
        var token = ExtractToken(ctx);
        if (_sessionSecurity.ValidateToken(token)) return true;

        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsJsonAsync(new
        {
            error = "unauthorized",
            message = "Session expired or invalid token. Please enter the 4-digit PIN again."
        }, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
        return false;
    }

    private static string? ExtractToken(HttpContext ctx)
    {
        var auth = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return auth["Bearer ".Length..].Trim();
        }

        return ctx.Request.Headers["X-SetuLAN-Token"].FirstOrDefault()
            ?? ctx.Request.Query["token"].FirstOrDefault();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }
}
