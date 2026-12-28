using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.ViewModels;

namespace SetuLAN.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _isShuttingDown;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        Loaded += async (_, _) => await _viewModel.InitializeAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isShuttingDown)
        {
            e.Cancel = true;
            _isShuttingDown = true;
            _ = ShutdownAndExitAsync();
        }
        base.OnClosing(e);
    }

    private async Task ShutdownAndExitAsync()
    {
        try
        {
            await _viewModel.DisposeAsync();
        }
        catch
        {
            // Ensure app always exits cleanly even if socket teardown throws.
        }
        finally
        {
            Close();
            Application.Current.Shutdown();
        }
    }

    private void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        var about = new AboutWindow { Owner = this };
        about.ShowDialog();
    }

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

    private void DropZone_DragEnter(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        DropZoneBorder.Opacity = 0.85;
        e.Handled = true;
    }

    private void DropZone_DragLeave(object sender, DragEventArgs e)
    {
        DropZoneBorder.Opacity = 1.0;
    }

    private void DropZone_Drop(object sender, DragEventArgs e)
    {
        DropZoneBorder.Opacity = 1.0;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            _viewModel.AddSharedPaths(paths);
        }
        e.Handled = true;
    }

    private void ClearDownloadHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasDownloadHistory) return;
        var confirm = MessageBox.Show(
            this,
            "Clear all entries from Download History?\n\nActual downloaded files on disk will NOT be deleted.",
            "Clear Download History",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            _viewModel.ClearHistory(TransferDirection.Download);
        }
    }

    private void ClearUploadHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasUploadHistory) return;
        var confirm = MessageBox.Show(
            this,
            "Clear all entries from Upload History?\n\nActual shared files on disk will NOT be deleted.",
            "Clear Upload History",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            _viewModel.ClearHistory(TransferDirection.Upload);
        }
    }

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
