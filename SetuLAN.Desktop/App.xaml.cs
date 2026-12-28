using System.IO;
using System.Windows;
using SetuLAN.Desktop.Services;
using SetuLAN.Desktop.ViewModels;
using SetuLAN.Desktop.Views;

namespace SetuLAN.Desktop;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var storage = new AppStorageService();
        var settings = storage.LoadSettings();
        ThemeManager.ApplyTheme(settings.Palette, settings.ThemeMode);

        _mainViewModel = new MainViewModel(storage, settings);

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();

        // Support Windows Explorer right-click "Send with SetuLAN" command-line file/folder paths.
        if (e.Args.Length > 0)
        {
            var validPaths = e.Args
                .Where(arg => !string.IsNullOrWhiteSpace(arg) && (File.Exists(arg) || Directory.Exists(arg)))
                .ToList();
            if (validPaths.Count > 0)
            {
                _mainViewModel.ApplyStartupPaths(validPaths);
            }
        }
    }
}
