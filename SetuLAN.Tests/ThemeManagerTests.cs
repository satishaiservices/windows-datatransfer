using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;
using Xunit;

namespace SetuLAN.Tests;

public class ThemeManagerTests
{
    [Theory]
    [InlineData(5, 59, false)]
    [InlineData(6, 0, true)]
    [InlineData(12, 0, true)]
    [InlineData(17, 59, true)]
    [InlineData(18, 0, false)]
    [InlineData(23, 59, false)]
    [InlineData(0, 0, false)]
    public void IsDayTime_Follows6AmTo6PmSchedule(int hour, int minute, bool expectedDay)
    {
        var time = new DateTime(2026, 12, 28, hour, minute, 0);
        Assert.Equal(expectedDay, ThemeManager.IsDayTime(time));
    }

    [Fact]
    public void ResolveIsNight_RespectsManualOverrideAndAutoMode()
    {
        var noon = new DateTime(2026, 12, 28, 12, 0, 0);
        var midnight = new DateTime(2026, 12, 28, 0, 30, 0);

        Assert.False(ThemeManager.ResolveIsNight(ThemeMode.Auto, noon));
        Assert.True(ThemeManager.ResolveIsNight(ThemeMode.Auto, midnight));
        Assert.False(ThemeManager.ResolveIsNight(ThemeMode.Day, midnight));
        Assert.True(ThemeManager.ResolveIsNight(ThemeMode.Night, noon));
    }

    [Theory]
    [InlineData(ThemePalette.CoffeeLatte, false, "Themes/CoffeeDay.xaml")]
    [InlineData(ThemePalette.CoffeeLatte, true, "Themes/CoffeeNight.xaml")]
    [InlineData(ThemePalette.SlateGray, false, "Themes/SlateDay.xaml")]
    [InlineData(ThemePalette.SlateGray, true, "Themes/SlateNight.xaml")]
    public void GetThemeDictionaryPath_MapsAllFourThemes(ThemePalette palette, bool isNight, string expected)
    {
        Assert.Equal(expected, ThemeManager.GetThemeDictionaryPath(palette, isNight));
    }
}
