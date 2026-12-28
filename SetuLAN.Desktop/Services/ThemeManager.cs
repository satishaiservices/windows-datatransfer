using System.Windows;
using SetuLAN.Desktop.Models;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Manages instant ResourceDictionary theme swapping across two palettes
/// (Dark Coffee &amp; Latte, Slate Blue &amp; Gray) and Day/Night modes with
/// Auto schedule (6:00 AM–6:00 PM Day, 6:00 PM–6:00 AM Night).
/// </summary>
public sealed class ThemeManager
{
    public const string ThemeMarkerPrefix = "Themes/";

    public static bool IsDayTime(DateTime localTime)
        => localTime.Hour is >= 6 and < 18;

    public static bool ResolveIsNight(ThemeMode mode, DateTime localNow) => mode switch
    {
        ThemeMode.Day => false,
        ThemeMode.Night => true,
        _ => !IsDayTime(localNow)
    };

    public static string GetThemeDictionaryPath(ThemePalette palette, bool isNight) => (palette, isNight) switch
    {
        (ThemePalette.CoffeeLatte, false) => "Themes/CoffeeDay.xaml",
        (ThemePalette.CoffeeLatte, true) => "Themes/CoffeeNight.xaml",
        (ThemePalette.SlateGray, false) => "Themes/SlateDay.xaml",
        (ThemePalette.SlateGray, true) => "Themes/SlateNight.xaml",
        _ => "Themes/CoffeeDay.xaml"
    };

    public static string GetPaletteDisplayName(ThemePalette palette) => palette switch
    {
        ThemePalette.CoffeeLatte => "Coffee & Latte",
        ThemePalette.SlateGray => "Slate Blue & Gray",
        _ => "Coffee & Latte"
    };

    public static void ApplyTheme(ThemePalette palette, ThemeMode mode, DateTime? localNow = null)
    {
        var app = Application.Current;
        if (app is null) return;

        bool isNight = ResolveIsNight(mode, localNow ?? DateTime.Now);
        var targetUri = new Uri($"pack://application:,,,/{GetThemeDictionaryPath(palette, isNight)}", UriKind.Absolute);
        var dictionaries = app.Resources.MergedDictionaries;

        var newDict = new ResourceDictionary { Source = targetUri };

        // Replace existing palette dictionary while keeping SharedStyles.xaml intact at the end.
        int existingIndex = -1;
        for (int i = 0; i < dictionaries.Count; i++)
        {
            var src = dictionaries[i].Source?.OriginalString;
            if (!string.IsNullOrEmpty(src) &&
                src.Contains(ThemeMarkerPrefix, StringComparison.OrdinalIgnoreCase) &&
                !src.EndsWith("SharedStyles.xaml", StringComparison.OrdinalIgnoreCase))
            {
                existingIndex = i;
                break;
            }
        }

        if (existingIndex >= 0)
        {
            dictionaries[existingIndex] = newDict;
        }
        else
        {
            dictionaries.Insert(0, newDict);
        }
    }
}
