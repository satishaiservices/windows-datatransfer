using System.Collections.ObjectModel;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Manages Download and Upload transfer history logs persisted under AppStorageService.
/// Deleting an entry or clearing a tab's history strictly removes log records ONLY —
/// actual files on disk are never touched or deleted.
/// </summary>
public sealed class TransferHistoryService
{
    private readonly AppStorageService _storage;

    public ObservableCollection<TransferHistoryEntry> DownloadHistory { get; } = [];
    public ObservableCollection<TransferHistoryEntry> UploadHistory { get; } = [];

    public TransferHistoryService(AppStorageService storage)
    {
        _storage = storage;
        Load();
    }

    public void Load()
    {
        DownloadHistory.Clear();
        UploadHistory.Clear();
        var data = _storage.LoadHistory();
        foreach (var entry in data.Downloads) DownloadHistory.Add(entry);
        foreach (var entry in data.Uploads) UploadHistory.Add(entry);
    }

    public void AddEntry(TransferHistoryEntry entry)
    {
        if (entry.Direction == TransferDirection.Download)
            DownloadHistory.Insert(0, entry);
        else
            UploadHistory.Insert(0, entry);
        Save();
    }

    public bool RemoveEntry(TransferHistoryEntry? entry, TransferDirection direction)
    {
        if (entry is null) return false;
        bool removed = direction == TransferDirection.Download
            ? DownloadHistory.Remove(entry)
            : UploadHistory.Remove(entry);
        if (removed) Save();
        return removed;
    }

    public void Clear(TransferDirection direction)
    {
        if (direction == TransferDirection.Download)
            DownloadHistory.Clear();
        else
            UploadHistory.Clear();
        Save();
    }

    public void Save()
    {
        _storage.SaveHistory(new TransferHistoryData
        {
            Downloads = DownloadHistory.ToList(),
            Uploads = UploadHistory.ToList()
        });
    }
}
