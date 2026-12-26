using WallpaperCycle.Services;
using Xunit;

namespace WallpaperCycle.Tests;

public sealed class SettingsStoreTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(-10, 1)]
    [InlineData(1, 1)]
    [InlineData(45, 45)]
    [InlineData(180, 180)]
    [InlineData(500, 180)]
    public void Normalize_ClampsIntervalMinutes(int input, int expected)
    {
        var settings = new AppSettings { IntervalMinutes = input };
        SettingsStore.Normalize(settings);
        Assert.Equal(expected, settings.IntervalMinutes);
    }

    [Theory]
    [InlineData(0, 250)]
    [InlineData(-100, 250)]
    [InlineData(249, 250)]
    [InlineData(250, 250)]
    [InlineData(900, 900)]
    [InlineData(2500, 2500)]
    [InlineData(4000, 4000)]
    [InlineData(5000, 4000)]
    public void Normalize_ClampsAnimationDurationMs(int input, int expected)
    {
        var settings = new AppSettings { AnimationDurationMs = input };
        SettingsStore.Normalize(settings);
        Assert.Equal(expected, settings.AnimationDurationMs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Normalize_DefaultsEmptyWallpaperFolder(string? folder)
    {
        var settings = new AppSettings { WallpaperFolder = folder! };
        SettingsStore.Normalize(settings);
        Assert.Equal(@"C:\Wallpapers", settings.WallpaperFolder);
    }

    [Fact]
    public void Normalize_PreservesValidWallpaperFolder()
    {
        var settings = new AppSettings { WallpaperFolder = @"D:\MyWallpapers" };
        SettingsStore.Normalize(settings);
        Assert.Equal(@"D:\MyWallpapers", settings.WallpaperFolder);
    }
}
