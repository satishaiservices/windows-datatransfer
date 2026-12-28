using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Centralized security helpers aligned with the SetuLAN Android companion (in.satishyadav.setulan):
/// - Strict file-type allow-list (Photos, Videos, PDFs, APKs, ZIPs, Folders, .txt)
/// - Explicit executable/script rejection (.exe, .bat, .ps1, .vbs, .cmd)
/// - Filename sanitization (strips script chars, null bytes, control chars, traversal markers)
/// - Relative subfolder validation and containment verification (blocks traversal & Zip-Slip)
/// - HTTP Range header parsing and safe Content-Disposition formatting
/// </summary>
public static partial class FileSecurityHelper
{
    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".heif", ".bmp", ".avif"
    };

    private static readonly HashSet<string> AllowedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".3gp", ".m4v"
    };

    private static readonly HashSet<string> ExplicitlyBlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".ps1", ".vbs", ".cmd"
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly Dictionary<string, string> ExtensionMimeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".heic"] = "image/heic",
        [".heif"] = "image/heif",
        [".bmp"] = "image/bmp",
        [".avif"] = "image/avif",
        [".mp4"] = "video/mp4",
        [".mkv"] = "video/x-matroska",
        [".mov"] = "video/quicktime",
        [".avi"] = "video/x-msvideo",
        [".webm"] = "video/webm",
        [".3gp"] = "video/3gpp",
        [".m4v"] = "video/x-m4v",
        [".pdf"] = "application/pdf",
        [".apk"] = "application/vnd.android.package-archive",
        [".zip"] = "application/zip",
        [".txt"] = "text/plain"
    };

    [GeneratedRegex(@"(?i)%2e|%2f|%5c|%00")]
    private static partial Regex EncodedTraversalRegex();

    [GeneratedRegex(@"^(?:/|[a-zA-Z]:)")]
    private static partial Regex AbsolutePathPrefixRegex();

    [GeneratedRegex(@"[<>:""/\\|?*;'`&$\x00-\x1F\x7F]")]
    private static partial Regex UnsafeFileNameCharsRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"(?is)<script\b[^>]*>.*?</script>|<[^>]*script[^>]*>|javascript:")]
    private static partial Regex ScriptTagRegex();

    [GeneratedRegex(@"^bytes=(\d*)-(\d*)$", RegexOptions.IgnoreCase)]
    private static partial Regex RangeHeaderRegex();

    public static bool IsExplicitlyBlockedExtension(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var decoded = DecodeForInspection(fileName);
        var ext = Path.GetExtension(decoded.Trim().TrimEnd('.'));
        return !string.IsNullOrEmpty(ext) && ExplicitlyBlockedExtensions.Contains(ext);
    }

    /// <summary>
    /// Returns the allowed <see cref="AllowedFileCategory"/> for a file or folder, or null if disallowed.
    /// Explicitly rejects .exe, .bat, .ps1, .vbs, .cmd regardless of claimed MIME type.
    /// </summary>
    public static AllowedFileCategory? ResolveAllowedCategory(string? fileName, string? mimeType = null, bool isDirectory = false)
    {
        if (isDirectory) return AllowedFileCategory.Folder;
        if (string.IsNullOrWhiteSpace(fileName) && string.IsNullOrWhiteSpace(mimeType)) return null;

        if (IsExplicitlyBlockedExtension(fileName)) return null;

        var ext = string.IsNullOrWhiteSpace(fileName)
            ? string.Empty
            : Path.GetExtension(DecodeForInspection(fileName).Trim().TrimEnd('.'));

        // Reject any double-extension masquerading if final extension isn't explicitly allowed
        var normalizedMime = mimeType?.Split(';')[0].Trim().ToLowerInvariant() ?? string.Empty;

        if (AllowedImageExtensions.Contains(ext)) return AllowedFileCategory.Photo;
        if (AllowedVideoExtensions.Contains(ext)) return AllowedFileCategory.Video;
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return AllowedFileCategory.Pdf;
        if (ext.Equals(".apk", StringComparison.OrdinalIgnoreCase)) return AllowedFileCategory.Apk;
        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) return AllowedFileCategory.Zip;
        if (ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)) return AllowedFileCategory.Text;

        // Allow MIME-based resolution only when no disallowed extension is present
        if (string.IsNullOrEmpty(ext))
        {
            if (normalizedMime.StartsWith("image/", StringComparison.Ordinal)) return AllowedFileCategory.Photo;
            if (normalizedMime.StartsWith("video/", StringComparison.Ordinal)) return AllowedFileCategory.Video;
            if (normalizedMime == "application/pdf") return AllowedFileCategory.Pdf;
            if (normalizedMime == "application/vnd.android.package-archive") return AllowedFileCategory.Apk;
            if (normalizedMime is "application/zip" or "application/x-zip-compressed") return AllowedFileCategory.Zip;
            if (normalizedMime == "text/plain") return AllowedFileCategory.Text;
        }

        return null;
    }

    public static string GetMimeTypeForFile(string fileName, AllowedFileCategory category)
    {
        var ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && ExtensionMimeMap.TryGetValue(ext, out var mime))
        {
            return mime;
        }
        return category.ToDefaultMimeType();
    }

    /// <summary>
    /// Iteratively URL-decodes up to 2 passes to catch double-encoded traversal payloads
    /// such as %252e%252e%252f.
    /// </summary>
    public static string DecodeForInspection(string raw)
    {
        var current = raw;
        for (int i = 0; i < 2; i++)
        {
            string decoded;
            try
            {
                decoded = WebUtility.UrlDecode(current.Replace("+", "%2B", StringComparison.Ordinal));
            }
            catch
            {
                return current;
            }
            if (string.Equals(decoded, current, StringComparison.Ordinal)) return current;
            current = decoded;
        }
        return current;
    }

    /// <summary>
    /// Sanitizes an untrusted filename from upload or zip entry metadata.
    /// Strips script tags/chars, null bytes, control chars, path separators, traversal sequences,
    /// and Windows reserved device names.
    /// </summary>
    public static string SanitizeFileName(string? raw, string fallback = "received_file")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;

        var decoded = DecodeForInspection(raw);
        var cleaned = ScriptTagRegex().Replace(decoded, string.Empty);
        cleaned = cleaned.Replace("\0", string.Empty, StringComparison.Ordinal);
        cleaned = cleaned.Replace('\\', '/');

        // Isolate basename after last slash
        cleaned = cleaned.TrimEnd('/');
        var lastSlash = cleaned.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            cleaned = cleaned[(lastSlash + 1)..];
        }

        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..") return fallback;

        cleaned = EncodedTraversalRegex().Replace(cleaned, string.Empty);
        cleaned = cleaned.Replace("..", string.Empty, StringComparison.Ordinal);
        cleaned = UnsafeFileNameCharsRegex().Replace(cleaned, "_");
        cleaned = MultiWhitespaceRegex().Replace(cleaned, " ");
        cleaned = cleaned.Trim().TrimStart('.').TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned)) return fallback;

        // Protect against Windows reserved device names (CON, PRN, NUL, COM1, etc.)
        var baseName = Path.GetFileNameWithoutExtension(cleaned);
        if (WindowsReservedNames.Contains(baseName))
        {
            cleaned = "_" + cleaned;
        }

        if (cleaned.Length > 180)
        {
            var ext = Path.GetExtension(cleaned);
            if (ext.Length is > 0 and <= 12)
            {
                cleaned = cleaned[..(180 - ext.Length)] + ext;
            }
            else
            {
                cleaned = cleaned[..180];
            }
        }

        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static bool IsUnsafePathPayload(string raw)
    {
        var decoded = DecodeForInspection(raw);

        if (raw.Contains('\0', StringComparison.Ordinal) || decoded.Contains('\0', StringComparison.Ordinal))
            return true;
        if (raw.Contains('\\', StringComparison.Ordinal) || decoded.Contains('\\', StringComparison.Ordinal))
            return true;
        if (raw.Any(c => char.IsControl(c) || c == '\x7F') || decoded.Any(c => char.IsControl(c) || c == '\x7F'))
            return true;
        if (EncodedTraversalRegex().IsMatch(raw))
            return true;
        if (AbsolutePathPrefixRegex().IsMatch(raw.TrimStart()) || AbsolutePathPrefixRegex().IsMatch(decoded.TrimStart()))
            return true;
        if (raw.Contains("..", StringComparison.Ordinal) || decoded.Contains("..", StringComparison.Ordinal))
            return true;

        var parts = decoded.Split('/');
        return parts.Any(p => p.Trim() == ".");
    }

    /// <summary>
    /// Validates a user-supplied subfolder query parameter (`sub`) into safe single path segments.
    /// Returns null if traversal, null bytes, control chars, backslashes, or absolute paths are detected.
    /// </summary>
    public static string[]? SanitizeRelativeSubPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        if (IsUnsafePathPayload(raw)) return null;

        var parts = raw.Split('/', StringSplitOptions.None);
        foreach (var part in parts)
        {
            if (string.IsNullOrEmpty(part) || part == "." || part.Contains("..", StringComparison.Ordinal))
            {
                return null;
            }
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }
        }

        return parts;
    }

    /// <summary>
    /// Resolves a validated relative subpath under <paramref name="rootFolderPath"/> and verifies
    /// via canonical full path comparison that the result stays strictly inside the root directory.
    /// Returns null if resolution escapes the root or encounters invalid segments.
    /// </summary>
    public static string? ResolveSafeChildPath(string rootFolderPath, string[] safeSegments)
    {
        var canonicalRoot = Path.GetFullPath(rootFolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = canonicalRoot;

        foreach (var segment in safeSegments)
        {
            if (string.IsNullOrEmpty(segment) || segment is "." or ".." || segment.Contains("..", StringComparison.Ordinal))
                return null;
            current = Path.Combine(current, segment);
        }

        var canonicalTarget = Path.GetFullPath(current);
        var rootWithSeparator = canonicalRoot + Path.DirectorySeparatorChar;

        if (!string.Equals(canonicalTarget, canonicalRoot, StringComparison.OrdinalIgnoreCase) &&
            !canonicalTarget.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return canonicalTarget;
    }

    /// <summary>
    /// Returns true if the target path is a symbolic link or junction (reparse point) so traversal
    /// attacks via symlinks inside shared folders are blocked.
    /// </summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return attrs.HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }

    public static string SanitizeZipEntryName(string rawSegment)
        => SanitizeFileName(rawSegment, "item").Replace("/", "_", StringComparison.Ordinal).Replace("\\", "_", StringComparison.Ordinal);

    /// <summary>
    /// Parses an HTTP Range header (`bytes=start-end`, `bytes=start-`, `bytes=-suffix`).
    /// Returns null if absent/ignored, or a ByteRange with Start == -1 if unsatisfiable (HTTP 416).
    /// </summary>
    public static ByteRange? ParseByteRange(string? rangeHeader, long totalSize)
    {
        if (string.IsNullOrWhiteSpace(rangeHeader) || totalSize <= 0) return null;

        var trimmed = rangeHeader.Trim();
        var match = RangeHeaderRegex().Match(trimmed);
        if (!match.Success) return null;

        var startStr = match.Groups[1].Value;
        var endStr = match.Groups[2].Value;

        if (string.IsNullOrEmpty(startStr) && string.IsNullOrEmpty(endStr))
            return null;

        if (string.IsNullOrEmpty(startStr))
        {
            if (!long.TryParse(endStr, out var suffixLength) || suffixLength <= 0)
                return new ByteRange(-1, -1);

            var start = Math.Max(0, totalSize - suffixLength);
            return new ByteRange(start, totalSize - 1);
        }

        if (!long.TryParse(startStr, out var parsedStart) || parsedStart < 0 || parsedStart >= totalSize)
            return new ByteRange(-1, -1);

        long parsedEnd;
        if (string.IsNullOrEmpty(endStr))
        {
            parsedEnd = totalSize - 1;
        }
        else if (!long.TryParse(endStr, out parsedEnd) || parsedEnd < parsedStart)
        {
            return new ByteRange(-1, -1);
        }
        else
        {
            parsedEnd = Math.Min(parsedEnd, totalSize - 1);
        }

        return new ByteRange(parsedStart, parsedEnd);
    }

    public static string BuildContentDispositionAttachment(string fileName)
    {
        var safe = SanitizeFileName(fileName);
        var asciiBuilder = new StringBuilder(safe.Length);
        foreach (var ch in safe)
        {
            asciiBuilder.Append(ch is >= (char)0x20 and <= (char)0x7E && ch != '"' && ch != ';' ? ch : '_');
        }
        var utf8Encoded = Uri.EscapeDataString(safe);
        return $"attachment; filename=\"{asciiBuilder}\"; filename*=UTF-8''{utf8Encoded}";
    }

    public static string GenerateUniqueDestinationPath(string directory, string sanitizedFileName)
    {
        var candidate = Path.Combine(directory, sanitizedFileName);
        if (!File.Exists(candidate)) return candidate;

        var nameWithoutExt = Path.GetFileNameWithoutExtension(sanitizedFileName);
        var ext = Path.GetExtension(sanitizedFileName);
        for (int i = 1; i < 10_000; i++)
        {
            var next = Path.Combine(directory, $"{nameWithoutExt} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }

        return Path.Combine(directory, $"{nameWithoutExt}_{Guid.NewGuid():N}{ext}");
    }
}
