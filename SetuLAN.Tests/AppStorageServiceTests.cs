using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;
using Xunit;

namespace SetuLAN.Tests;

public class AppStorageServiceTests
{
    [Fact]
    public void DefaultBaseDirectory_UsesLocalApplicationData()
    {
        var service = new AppStorageService();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.StartsWith(localAppData, service.BaseDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsAndHistory_RoundTripCleanlyInIsolatedDirectory()
    {
        var tempDir = Directory.CreateTempSubdirectory("setulan_storage_");
        try
        {
            var service = new AppStorageService(tempDir.FullName);

            var settings = new AppSettings
            {
                Palette = ThemePalette.SlateGray,
                ThemeMode = ThemeMode.Night,
                PreferredAdapterIp = "192.168.1.55"
            };
            service.SaveSettings(settings);

            var loadedSettings = service.LoadSettings();
            Assert.Equal(ThemePalette.SlateGray, loadedSettings.Palette);
            Assert.Equal(ThemeMode.Night, loadedSettings.ThemeMode);
            Assert.Equal("192.168.1.55", loadedSettings.PreferredAdapterIp);

            var history = new TransferHistoryData
            {
                Downloads =
                [
                    new TransferHistoryEntry("d1", "photo.jpg", 2048, "Pixel 9", TransferDirection.Download, DateTimeOffset.UtcNow)
                ],
                Uploads =
                [
                    new TransferHistoryEntry("u1", "report.pdf", 4096, "Galaxy S24", TransferDirection.Upload, DateTimeOffset.UtcNow)
                ]
            };
            service.SaveHistory(history);

            var loadedHistory = service.LoadHistory();
            Assert.Single(loadedHistory.Downloads);
            Assert.Equal("photo.jpg", loadedHistory.Downloads[0].FileName);
            Assert.Single(loadedHistory.Uploads);
            Assert.Equal("report.pdf", loadedHistory.Uploads[0].FileName);

            service.AppendLog("Unit test log entry");
            Assert.True(Directory.Exists(service.LogsDirectory));
            Assert.NotEmpty(Directory.GetFiles(service.LogsDirectory, "*.log"));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
