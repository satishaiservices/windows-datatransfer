using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.ViewModels;

namespace SetuLAN.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsSharing))
            {
                ToggleSharingButton.Content = _viewModel.IsSharing ? "Stop Sharing" : "Start Sharing";
            }
        };
        Closing += async (_, _) => await _viewModel.DisposeAsync();
    }

    private async void ToggleSharingButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleSharingButton.IsEnabled = false;
        try
        {
            if (_viewModel.IsSharing)
            {
                await _viewModel.StopSharingAsync();
            }
            else
            {
                await _viewModel.StartSharingAsync();
            }
        }
        finally
        {
            ToggleSharingButton.IsEnabled = true;
        }
    }

    private void RefreshAdaptersButton_Click(object sender, RoutedEventArgs e)
        => _viewModel.RefreshAdapters();

    private void ResetSessionButton_Click(object sender, RoutedEventArgs e)
        => _viewModel.ResetSession();

    private void AddFilesButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Files to Share via SetuLAN",
            Multiselect = true,
            Filter = "Allowed SetuLAN Files|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.heic;*.heif;*.bmp;*.avif;*.mp4;*.mkv;*.mov;*.avi;*.webm;*.3gp;*.m4v;*.pdf;*.apk;*.zip;*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.AddSharedPaths(dialog.FileNames);
        }
    }

    private void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Folder to Share via SetuLAN"
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _viewModel.AddSharedPaths([dialog.FolderName]);
        }
    }

    private void RemoveSharedItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SharedItem item })
        {
            _viewModel.RemoveSharedItem(item);
        }
    }

    private void ClearSharedButton_Click(object sender, RoutedEventArgs e)
        => _viewModel.ClearSharedItems();

    private void OpenReceiveFolderButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_viewModel.ReceiveDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = _viewModel.ReceiveDirectory,
            UseShellExecute = true
        });
    }
}
