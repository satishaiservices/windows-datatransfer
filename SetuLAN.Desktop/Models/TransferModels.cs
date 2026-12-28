using System.Net;
using System.Net.NetworkInformation;

namespace SetuLAN.Desktop.Models;

public enum AllowedFileCategory
{
    Photo,
    Video,
    Pdf,
    Apk,
    Zip,
    Text,
    Folder
}

public enum ThemePalette
{
    CoffeeLatte,
    SlateGray
}

public enum ThemeMode
{
    Auto,
    Day,
    Night
}

public enum TransferDirection
{
    Download,
    Upload
}

public static class AllowedFileCategoryExtensions
{
    public static string ToDisplayLabel(this AllowedFileCategory category) => category switch
    {
        AllowedFileCategory.Photo => "Photo",
        AllowedFileCategory.Video => "Video",
        AllowedFileCategory.Pdf => "PDF",
        AllowedFileCategory.Apk => "APK",
        AllowedFileCategory.Zip => "ZIP",
        AllowedFileCategory.Text => "TXT",
        AllowedFileCategory.Folder => "Folder",
        _ => "File"
    };

    public static string ToDefaultMimeType(this AllowedFileCategory category) => category switch
    {
        AllowedFileCategory.Photo => "image/*",
        AllowedFileCategory.Video => "video/*",
        AllowedFileCategory.Pdf => "application/pdf",
        AllowedFileCategory.Apk => "application/vnd.android.package-archive",
        AllowedFileCategory.Zip => "application/zip",
        AllowedFileCategory.Text => "text/plain",
        AllowedFileCategory.Folder => "application/zip",
        _ => "application/octet-stream"
    };
}

public sealed record NetworkAdapterInfo(
    string Id,
    string Name,
    string Description,
    NetworkInterfaceType InterfaceType,
    IPAddress IpAddress,
    bool IsLinkLocalApipa)
{
    public bool IsEthernet => InterfaceType is NetworkInterfaceType.Ethernet
        or NetworkInterfaceType.Ethernet3Megabit
        or NetworkInterfaceType.FastEthernetT
        or NetworkInterfaceType.FastEthernetFx
        or NetworkInterfaceType.GigabitEthernet;

    public bool IsWiFi => InterfaceType == NetworkInterfaceType.Wireless80211;

    public string KindLabel => IsEthernet
        ? (IsLinkLocalApipa ? "Ethernet (Direct / APIPA)" : "Ethernet")
        : (IsWiFi ? "Wi-Fi" : InterfaceType.ToString());

    public string DisplayLabel => $"{KindLabel} — {IpAddress} ({Name})";
}

public sealed class NearbyDevice
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Host { get; init; }
    public required int Port { get; init; }
    public string Platform { get; init; } = "Unknown";
    public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;

    public string EndpointDisplay => $"{Host}:{Port}";
}

public sealed record SharedItem(
    string Id,
    string LocalPath,
    string DisplayName,
    string MimeType,
    long SizeBytes,
    AllowedFileCategory Category,
    bool IsDirectory,
    DateTimeOffset AddedAt)
{
    public string FormattedSize => IsDirectory ? "Folder" : FormatBytes(SizeBytes);

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }
        return unitIndex == 0 ? $"{bytes} B" : $"{value:F1} {units[unitIndex]}";
    }
}

public sealed record ReceivedFile(
    string Id,
    string DisplayName,
    string SavedPath,
    long SizeBytes,
    AllowedFileCategory Category,
    DateTimeOffset ReceivedAt)
{
    public string FormattedSize => SharedItem.FormatBytes(SizeBytes);
}

public sealed record RemoteSharedFile(
    string Id,
    string Name,
    long SizeBytes,
    string Category,
    bool IsDirectory,
    string SubPath = "")
{
    public string FormattedSize => IsDirectory ? "Folder" : SharedItem.FormatBytes(SizeBytes);
}

public sealed record TransferHistoryEntry(
    string Id,
    string FileName,
    long SizeBytes,
    string PeerLabel,
    TransferDirection Direction,
    DateTimeOffset CompletedAt,
    string Status = "Completed",
    string? LocalPath = null)
{
    public string FormattedSize => SizeBytes > 0 ? SharedItem.FormatBytes(SizeBytes) : "Folder / Stream";
    public string FormattedTimestamp => CompletedAt.ToLocalTime().ToString("dd MMM, HH:mm");
}

public sealed record ActiveTransfer(
    string Id,
    string FileName,
    long BytesTransferred,
    long TotalBytes,
    double SpeedMbPerSec,
    string PeerLabel,
    bool IsIncoming)
{
    public double ProgressFraction => TotalBytes > 0
        ? Math.Clamp((double)BytesTransferred / TotalBytes, 0.0, 1.0)
        : 0.0;

    public double ProgressPercent => ProgressFraction * 100.0;
    public string FormattedPercent => TotalBytes > 0 ? $"{ProgressPercent:F0}%" : "Streaming...";
    public string FormattedSpeed => $"{SpeedMbPerSec:F1} MB/s";
    public string FormattedTransferred => TotalBytes > 0
        ? $"{SharedItem.FormatBytes(BytesTransferred)} / {SharedItem.FormatBytes(TotalBytes)}"
        : SharedItem.FormatBytes(BytesTransferred);
}

public enum PairAttemptResultKind
{
    Success,
    InvalidPin,
    Locked,
    SessionInactive
}

public sealed record PairAttemptResult(
    PairAttemptResultKind Kind,
    string? Token = null,
    int AttemptsRemaining = 0,
    int RetryAfterSeconds = 0,
    int ExpiresInSeconds = 0,
    string? Message = null);

public sealed record ByteRange(long Start, long EndInclusive)
{
    public long ContentLength => EndInclusive - Start + 1;
}

public sealed record SessionStateSnapshot(
    bool IsActive,
    string Pin,
    string? BoundIp,
    int Port,
    string? PairingUrl,
    bool IsPaired,
    int AutoOffRemainingSeconds)
{
    public string FormattedAutoOff
    {
        get
        {
            var clamped = Math.Max(0, AutoOffRemainingSeconds);
            return $"{clamped / 60:D2}:{clamped % 60:D2}";
        }
    }
}

public sealed class AppSettings
{
    public ThemePalette Palette { get; set; } = ThemePalette.CoffeeLatte;
    public ThemeMode ThemeMode { get; set; } = ThemeMode.Auto;
    public string? PreferredAdapterIp { get; set; }
}

public sealed class TransferHistoryData
{
    public List<TransferHistoryEntry> Downloads { get; set; } = [];
    public List<TransferHistoryEntry> Uploads { get; set; } = [];
}
