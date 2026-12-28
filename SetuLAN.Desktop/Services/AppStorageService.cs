using System.IO;
using System.Text.Json;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Persists SetuLAN settings, transfer history, and diagnostic logs strictly under
/// Environment.SpecialFolder.LocalApplicationData (%LocalAppData%\SetuLAN\) so the app
/// never requires admin rights and remains Microsoft Store (MSIX/WACK) ready.
/// </summary>
public sealed class AppStorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _logLock = new();

    public string BaseDirectory { get; }
    public string LogsDirectory { get; }
    public string SettingsPath { get; }
    public string HistoryPath { get; }

    public AppStorageService(string? customBaseDirectory = null)
    {
        BaseDirectory = string.IsNullOrWhiteSpace(customBaseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SetuLAN")
            : Path.GetFullPath(customBaseDirectory);
        LogsDirectory = Path.Combine(BaseDirectory, "logs");
        SettingsPath = Path.Combine(BaseDirectory, "settings.json");
        HistoryPath = Path.Combine(BaseDirectory, "history.json");
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            var json = File.ReadAllText(SettingsPath);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(BaseDirectory);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Non-fatal persistence failure.
        }
    }

    public TransferHistoryData LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return new TransferHistoryData();
            var json = File.ReadAllText(HistoryPath);
            return JsonSerializer.Deserialize<TransferHistoryData>(json, JsonOptions) ?? new TransferHistoryData();
        }
        catch
        {
            return new TransferHistoryData();
        }
    }

    public void SaveHistory(TransferHistoryData history)
    {
        try
        {
            Directory.CreateDirectory(BaseDirectory);
            var json = JsonSerializer.Serialize(history, JsonOptions);
            File.WriteAllText(HistoryPath, json);
        }
        catch
        {
            // Non-fatal persistence failure.
        }
    }

    public void AppendLog(string message)
    {
        try
        {
            lock (_logLock)
            {
                Directory.CreateDirectory(LogsDirectory);
                var logFile = Path.Combine(LogsDirectory, $"setulan-{DateTime.UtcNow:yyyy-MM-dd}.log");
                File.AppendAllText(logFile, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Never crash on logging.
        }
    }
}
