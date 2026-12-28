using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;
using Xunit;

namespace SetuLAN.Tests;

public class FileSecurityHelperTests
{
    [Theory]
    [InlineData("photo.jpg", AllowedFileCategory.Photo)]
    [InlineData("clip.mp4", AllowedFileCategory.Video)]
    [InlineData("report.pdf", AllowedFileCategory.Pdf)]
    [InlineData("SetuLAN.apk", AllowedFileCategory.Apk)]
    [InlineData("archive.zip", AllowedFileCategory.Zip)]
    [InlineData("notes.txt", AllowedFileCategory.Text)]
    public void ResolveAllowedCategory_AllowsExpectedTypes(string fileName, AllowedFileCategory expected)
    {
        Assert.Equal(expected, FileSecurityHelper.ResolveAllowedCategory(fileName));
    }

    [Theory]
    [InlineData("installer.exe")]
    [InlineData("script.bat")]
    [InlineData("payload.ps1")]
    [InlineData("dropper.vbs")]
    [InlineData("runner.cmd")]
    [InlineData("EVIL.EXE")]
    [InlineData("..\\..\\evil.exe")]
    [InlineData("unknown.dll")]
    public void ResolveAllowedCategory_RejectsExecutablesAndDisallowedTypes(string fileName)
    {
        Assert.Null(FileSecurityHelper.ResolveAllowedCategory(fileName, "image/png"));
    }

    [Fact]
    public void SanitizeFileName_StripsTraversalNullScriptAndReservedChars()
    {
        Assert.Equal("safe.txt", FileSecurityHelper.SanitizeFileName("../../<script>alert(1)</script>safe.txt"));
        Assert.Equal("photo.png", FileSecurityHelper.SanitizeFileName("C:\\Windows\\System32\\photo\0.png"));
        Assert.Equal("_CON.txt", FileSecurityHelper.SanitizeFileName("CON.txt"));
        Assert.Equal("received_file", FileSecurityHelper.SanitizeFileName("../../../"));
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("%2e%2e%2fsecret.txt")]
    [InlineData("%252e%252e%252fsecret.txt")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("/etc/passwd")]
    [InlineData("docs\0/file.txt")]
    [InlineData("sub/./file.txt")]
    public void SanitizeRelativeSubPath_BlocksUnsafePayloads(string raw)
    {
        Assert.Null(FileSecurityHelper.SanitizeRelativeSubPath(raw));
    }

    [Fact]
    public void SanitizeRelativeSubPath_AllowsCleanNestedSegments()
    {
        var result = FileSecurityHelper.SanitizeRelativeSubPath("Photos/2026/Trip");
        Assert.NotNull(result);
        Assert.Equal(["Photos", "2026", "Trip"], result);
    }

    [Fact]
    public void ResolveSafeChildPath_StaysStrictlyInsideRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "setulan_root_test");
        var resolved = FileSecurityHelper.ResolveSafeChildPath(root, ["sub", "file.txt"]);
        Assert.NotNull(resolved);
        Assert.StartsWith(Path.GetFullPath(root), resolved, StringComparison.OrdinalIgnoreCase);

        Assert.Null(FileSecurityHelper.ResolveSafeChildPath(root, ["..", "escape.txt"]));
    }

    [Fact]
    public void ParseByteRange_HandlesValidSuffixAndUnsatisfiableRanges()
    {
        var exact = FileSecurityHelper.ParseByteRange("bytes=10-19", 100);
        Assert.NotNull(exact);
        Assert.Equal(10, exact.Start);
        Assert.Equal(19, exact.EndInclusive);
        Assert.Equal(10, exact.ContentLength);

        var openEnded = FileSecurityHelper.ParseByteRange("bytes=50-", 100);
        Assert.NotNull(openEnded);
        Assert.Equal(50, openEnded.Start);
        Assert.Equal(99, openEnded.EndInclusive);

        var suffix = FileSecurityHelper.ParseByteRange("bytes=-15", 100);
        Assert.NotNull(suffix);
        Assert.Equal(85, suffix.Start);
        Assert.Equal(99, suffix.EndInclusive);

        var invalid = FileSecurityHelper.ParseByteRange("bytes=150-200", 100);
        Assert.NotNull(invalid);
        Assert.Equal(-1, invalid.Start);
    }
}
