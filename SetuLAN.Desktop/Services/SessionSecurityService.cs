using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Manages SetuLAN session security:
/// - Cryptographically random 4-digit PIN & 256-bit session token (RandomNumberGenerator)
/// - Strictly 1-to-1 pairing (single active token slot)
/// - 5 consecutive failed PIN attempts trigger a 30-second lockout (HTTP 429)
/// - Strict UUID-to-local-path allow-list (raw Windows paths never leave the service)
/// - ResetSession() immediately cancels active CancellationTokenSources, clears tokens,
///   rotates to a brand-new 4-digit PIN, and produces a fresh session state
/// - 5-minute inactivity auto-off timer that resets on every streamed chunk
/// </summary>
public sealed class SessionSecurityService : IDisposable
{
    public const int DefaultMaxFailedAttempts = 5;
    public static readonly TimeSpan DefaultLockoutDuration = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultInactivityTimeout = TimeSpan.FromMinutes(5);
    public const int DefaultPort = 8080;

    private readonly object _sync = new();
    private readonly int _maxFailedAttempts;
    private readonly TimeSpan _lockoutDuration;
    private readonly TimeSpan _inactivityTimeout;
    private readonly Func<DateTimeOffset> _utcNow;

    private readonly ConcurrentDictionary<string, SharedItem> _sharedItems = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FailureRecord> _failureRecords = new(StringComparer.Ordinal);
    private readonly List<CancellationTokenSource> _activeTransferCts = [];

    private CancellationTokenSource _sessionCts = new();
    private Timer? _inactivityTimer;
    private bool _disposed;

    private bool _isActive;
    private string _currentPin = string.Empty;
    private string? _activeToken;
    private string? _pairedClientKey;
    private string? _boundIp;
    private int _port = DefaultPort;
    private DateTimeOffset _lastActivityUtc;
    private long _sessionEpoch;

    public event Action<SessionStateSnapshot>? SessionStateChanged;
    public event Action? SessionAutoTimedOut;

    public SessionSecurityService(
        int maxFailedAttempts = DefaultMaxFailedAttempts,
        TimeSpan? lockoutDuration = null,
        TimeSpan? inactivityTimeout = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _maxFailedAttempts = maxFailedAttempts > 0 ? maxFailedAttempts : DefaultMaxFailedAttempts;
        _lockoutDuration = lockoutDuration ?? DefaultLockoutDuration;
        _inactivityTimeout = inactivityTimeout ?? DefaultInactivityTimeout;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _lastActivityUtc = _utcNow();
    }

    public string CurrentPin
    {
        get { lock (_sync) return _currentPin; }
    }

    public bool IsActive
    {
        get { lock (_sync) return _isActive; }
    }

    public bool IsPaired
    {
        get { lock (_sync) return !string.IsNullOrEmpty(_activeToken); }
    }

    public string? BoundIp
    {
        get { lock (_sync) return _boundIp; }
    }

    public int Port
    {
        get { lock (_sync) return _port; }
    }

    public long SessionEpoch
    {
        get { lock (_sync) return _sessionEpoch; }
    }

    public string? CurrentPairingUrl
    {
        get
        {
            lock (_sync)
            {
                return BuildPairingUrlLocked();
            }
        }
    }

    public CancellationToken SessionCancellationToken
    {
        get { lock (_sync) return _sessionCts.Token; }
    }

    public TimeSpan InactivityTimeout => _inactivityTimeout;

    /// <summary>
    /// Starts a new active sharing session bound to <paramref name="boundIp"/> and <paramref name="port"/>.
    /// </summary>
    public SessionStateSnapshot StartSession(string boundIp, int port = DefaultPort)
    {
        SessionStateSnapshot snapshot;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancelAndReplaceSessionCtsLocked();

            _boundIp = boundIp;
            _port = port;
            _isActive = true;
            _activeToken = null;
            _pairedClientKey = null;
            _currentPin = GeneratePin();
            _failureRecords.Clear();
            _lastActivityUtc = _utcNow();
            _sessionEpoch++;

            StartOrResetTimerLocked();
            snapshot = CreateSnapshotLocked();
        }

        SessionStateChanged?.Invoke(snapshot);
        return snapshot;
    }

    /// <summary>
    /// Stops the active session, cancels all active transfers, clears tokens, and clears the PIN.
    /// </summary>
    public SessionStateSnapshot StopSession()
    {
        SessionStateSnapshot snapshot;
        lock (_sync)
        {
            CancelAndReplaceSessionCtsLocked();
            _isActive = false;
            _activeToken = null;
            _pairedClientKey = null;
            _currentPin = string.Empty;
            _failureRecords.Clear();
            StopTimerLocked();
            snapshot = CreateSnapshotLocked();
        }

        SessionStateChanged?.Invoke(snapshot);
        return snapshot;
    }

    /// <summary>
    /// Immediately cancels active CancellationTokenSources, clears paired tokens, rotates to a
    /// brand-new 4-digit PIN, clears lockouts, and generates a fresh URL/session state.
    /// </summary>
    public SessionStateSnapshot ResetSession(string? newBoundIp = null, int? newPort = null)
    {
        SessionStateSnapshot snapshot;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancelAndReplaceSessionCtsLocked();

            if (!string.IsNullOrWhiteSpace(newBoundIp))
                _boundIp = newBoundIp;
            if (newPort.HasValue)
                _port = newPort.Value;

            _activeToken = null;
            _pairedClientKey = null;
            _failureRecords.Clear();
            _currentPin = GeneratePin();
            _lastActivityUtc = _utcNow();
            _sessionEpoch++;

            if (_isActive)
            {
                StartOrResetTimerLocked();
            }

            snapshot = CreateSnapshotLocked();
        }

        SessionStateChanged?.Invoke(snapshot);
        return snapshot;
    }

    /// <summary>
    /// Attempts to pair a client using the 4-digit PIN.
    /// Enforces 5 consecutive failures -> 30-second lockout and strictly 1-to-1 active pairing.
    /// </summary>
    public PairAttemptResult AttemptPair(string clientKey, string? candidatePin)
    {
        var normalizedKey = string.IsNullOrWhiteSpace(clientKey) ? "unknown" : clientKey.Trim();
        var now = _utcNow();
        SessionStateSnapshot? stateChange = null;
        PairAttemptResult result;

        lock (_sync)
        {
            if (!_isActive || string.IsNullOrEmpty(_currentPin))
            {
                return new PairAttemptResult(
                    PairAttemptResultKind.SessionInactive,
                    Message: "No active SetuLAN sharing session.");
            }

            var record = _failureRecords.GetOrAdd(normalizedKey, _ => new FailureRecord());
            if (record.LockedUntilUtc.HasValue && record.LockedUntilUtc.Value > now)
            {
                var remainingSeconds = Math.Max(1, (int)Math.Ceiling((record.LockedUntilUtc.Value - now).TotalSeconds));
                return new PairAttemptResult(
                    PairAttemptResultKind.Locked,
                    RetryAfterSeconds: remainingSeconds,
                    Message: $"Too many failed attempts. Try again in {remainingSeconds}s.");
            }

            if (record.LockedUntilUtc.HasValue && record.LockedUntilUtc.Value <= now)
            {
                record.Failures = 0;
                record.LockedUntilUtc = null;
            }

            var provided = candidatePin?.Trim() ?? string.Empty;
            if (!ConstantTimeEquals(_currentPin, provided))
            {
                record.Failures++;
                if (record.Failures >= _maxFailedAttempts)
                {
                    record.Failures = 0;
                    record.LockedUntilUtc = now.Add(_lockoutDuration);
                    var retrySec = Math.Max(1, (int)Math.Ceiling(_lockoutDuration.TotalSeconds));
                    return new PairAttemptResult(
                        PairAttemptResultKind.Locked,
                        RetryAfterSeconds: retrySec,
                        Message: $"Too many failed attempts. Pairing locked for {retrySec}s.");
                }

                var left = Math.Max(0, _maxFailedAttempts - record.Failures);
                return new PairAttemptResult(
                    PairAttemptResultKind.InvalidPin,
                    AttemptsRemaining: left,
                    Message: "Invalid 4-digit PIN.");
            }

            // Strictly 1-to-1: issue a fresh CSPRNG session token replacing any prior paired slot.
            _failureRecords.TryRemove(normalizedKey, out _);
            var token = GenerateSessionToken();
            _activeToken = token;
            _pairedClientKey = normalizedKey;
            _lastActivityUtc = now;
            StartOrResetTimerLocked();

            result = new PairAttemptResult(
                PairAttemptResultKind.Success,
                Token: token,
                ExpiresInSeconds: GetRemainingAutoOffSecondsLocked(now));
            stateChange = CreateSnapshotLocked(now);
        }

        if (stateChange is not null)
        {
            SessionStateChanged?.Invoke(stateChange);
        }
        return result;
    }

    public bool ValidateToken(string? candidateToken)
    {
        if (string.IsNullOrWhiteSpace(candidateToken)) return false;

        lock (_sync)
        {
            if (!_isActive || string.IsNullOrEmpty(_activeToken)) return false;
            return ConstantTimeEquals(_activeToken, candidateToken.Trim());
        }
    }

    public void RevokeToken(string? token)
    {
        SessionStateSnapshot? snapshot = null;
        lock (_sync)
        {
            if (string.IsNullOrEmpty(_activeToken) || string.IsNullOrWhiteSpace(token)) return;
            if (ConstantTimeEquals(_activeToken, token.Trim()))
            {
                _activeToken = null;
                _pairedClientKey = null;
                snapshot = CreateSnapshotLocked();
            }
        }

        if (snapshot is not null)
        {
            SessionStateChanged?.Invoke(snapshot);
        }
    }

    /// <summary>
    /// Resets the 5-minute inactivity auto-off timer. Called on every streamed chunk and API call.
    /// </summary>
    public void TouchActivity()
    {
        lock (_sync)
        {
            if (!_isActive) return;
            _lastActivityUtc = _utcNow();
            StartOrResetTimerLocked();
        }
    }

    public int GetRemainingAutoOffSeconds()
    {
        lock (_sync)
        {
            return GetRemainingAutoOffSecondsLocked(_utcNow());
        }
    }

    /// <summary>
    /// Evaluates whether the inactivity timeout has elapsed and stops the session if so.
    /// Exposed for deterministic unit testing and invoked automatically by the internal timer.
    /// </summary>
    public bool CheckInactivityTimeout()
    {
        SessionStateSnapshot? snapshot = null;
        lock (_sync)
        {
            if (!_isActive) return false;
            var elapsed = _utcNow() - _lastActivityUtc;
            if (elapsed < _inactivityTimeout) return false;

            CancelAndReplaceSessionCtsLocked();
            _isActive = false;
            _activeToken = null;
            _pairedClientKey = null;
            _currentPin = string.Empty;
            _failureRecords.Clear();
            StopTimerLocked();
            snapshot = CreateSnapshotLocked();
        }

        SessionStateChanged?.Invoke(snapshot);
        SessionAutoTimedOut?.Invoke();
        return true;
    }

    /// <summary>
    /// Creates a linked CancellationTokenSource for an active upload/download stream so
    /// ResetSession() or StopSession() immediately aborts in-flight transfers.
    /// </summary>
    public CancellationTokenSource RegisterTransferCancellation(CancellationToken requestAborted)
    {
        lock (_sync)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token, requestAborted);
            _activeTransferCts.Add(cts);
            return cts;
        }
    }

    public void UnregisterTransferCancellation(CancellationTokenSource cts)
    {
        lock (_sync)
        {
            _activeTransferCts.Remove(cts);
        }
        cts.Dispose();
    }

    /// <summary>
    /// Registers a local file or folder in the UUID allow-list. Only allowed categories are accepted.
    /// Returns the generated UUID-backed SharedItem or null if rejected.
    /// </summary>
    public SharedItem? RegisterSharedPath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return null;
        var fullPath = Path.GetFullPath(localPath);

        if (Directory.Exists(fullPath))
        {
            var dirInfo = new DirectoryInfo(fullPath);
            var item = new SharedItem(
                Id: Guid.NewGuid().ToString("D"),
                LocalPath: fullPath,
                DisplayName: dirInfo.Name,
                MimeType: AllowedFileCategory.Folder.ToDefaultMimeType(),
                SizeBytes: 0,
                Category: AllowedFileCategory.Folder,
                IsDirectory: true,
                AddedAt: _utcNow());
            _sharedItems[item.Id] = item;
            return item;
        }

        if (File.Exists(fullPath))
        {
            var fileInfo = new FileInfo(fullPath);
            var category = FileSecurityHelper.ResolveAllowedCategory(fileInfo.Name);
            if (category is null) return null;

            var item = new SharedItem(
                Id: Guid.NewGuid().ToString("D"),
                LocalPath: fullPath,
                DisplayName: fileInfo.Name,
                MimeType: FileSecurityHelper.GetMimeTypeForFile(fileInfo.Name, category.Value),
                SizeBytes: fileInfo.Length,
                Category: category.Value,
                IsDirectory: false,
                AddedAt: _utcNow());
            _sharedItems[item.Id] = item;
            return item;
        }

        return null;
    }

    public bool RemoveSharedItem(string id) => _sharedItems.TryRemove(id, out _);

    public void ClearSharedItems() => _sharedItems.Clear();

    public SharedItem? TryGetSharedItem(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _sharedItems.TryGetValue(id, out var item) ? item : null;
    }

    public IReadOnlyCollection<SharedItem> GetSharedItems()
        => _sharedItems.Values.OrderBy(i => i.AddedAt).ToList();

    public SessionStateSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return CreateSnapshotLocked();
        }
    }

    public static string GeneratePin()
    {
        int value = RandomNumberGenerator.GetInt32(0, 10_000);
        return value.ToString("D4");
    }

    public static string GenerateSessionToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static bool ConstantTimeEquals(string expected, string actual)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual)) return false;
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private SessionStateSnapshot CreateSnapshotLocked(DateTimeOffset? now = null)
    {
        var timestamp = now ?? _utcNow();
        return new SessionStateSnapshot(
            IsActive: _isActive,
            Pin: _currentPin,
            BoundIp: _boundIp,
            Port: _port,
            PairingUrl: BuildPairingUrlLocked(),
            IsPaired: !string.IsNullOrEmpty(_activeToken),
            AutoOffRemainingSeconds: GetRemainingAutoOffSecondsLocked(timestamp));
    }

    private string? BuildPairingUrlLocked()
    {
        if (!_isActive || string.IsNullOrWhiteSpace(_boundIp)) return null;
        // Include a cache-busting epoch parameter so ResetSession() yields a visibly fresh URL state.
        return $"http://{_boundIp}:{_port}/?s={_sessionEpoch}";
    }

    private int GetRemainingAutoOffSecondsLocked(DateTimeOffset now)
    {
        if (!_isActive) return (int)Math.Ceiling(_inactivityTimeout.TotalSeconds);
        var remaining = _inactivityTimeout - (now - _lastActivityUtc);
        if (remaining <= TimeSpan.Zero) return 0;
        return (int)Math.Ceiling(remaining.TotalSeconds);
    }

    private void CancelAndReplaceSessionCtsLocked()
    {
        var oldSessionCts = _sessionCts;
        _sessionCts = new CancellationTokenSource();

        var activeCopies = _activeTransferCts.ToArray();
        _activeTransferCts.Clear();

        try { oldSessionCts.Cancel(); } catch { /* ignore */ }
        foreach (var cts in activeCopies)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }
        oldSessionCts.Dispose();
    }

    private void StartOrResetTimerLocked()
    {
        if (_disposed) return;
        if (_inactivityTimer is null)
        {
            _inactivityTimer = new Timer(_ => CheckInactivityTimeout(), null, _inactivityTimeout, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _inactivityTimer.Change(_inactivityTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    private void StopTimerLocked()
    {
        _inactivityTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _isActive = false;
            StopTimerLocked();
            _inactivityTimer?.Dispose();
            _inactivityTimer = null;
            CancelAndReplaceSessionCtsLocked();
            _sessionCts.Dispose();
        }
    }

    private sealed class FailureRecord
    {
        public int Failures { get; set; }
        public DateTimeOffset? LockedUntilUtc { get; set; }
    }
}
