using System.IO;
using System.Text.Json;

namespace WallpaperCycle.Services;

internal sealed class AppSettings
{
    public string WallpaperFolder { get; set; } = @"C:\Wallpapers";
    public int IntervalMinutes { get; set; } = 1;
    public int AnimationDurationMs { get; set; } = 900;
    public bool PauseOnFullscreen { get; set; } = true;
    public bool Shuffle { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public string? LastWallpaperPath { get; set; }
    public bool IsPinned { get; set; }

    // v1.1 settings
    public TransitionType TransitionType { get; set; } = TransitionType.Grow;
    public TransitionOrigin TransitionOrigin { get; set; } = TransitionOrigin.Center;
    public double WipeAngleDegrees { get; set; } = 30.0;
    public bool IndependentMonitors { get; set; } = false;
    public Dictionary<string, string> LastMonitorWallpapers { get; set; } = new();
    public List<WallpaperBucket> Buckets { get; set; } = new();
    public string? ActiveBucketName { get; set; }
    public bool PauseOnBattery { get; set; } = false;
    public bool GlobalHotkeysEnabled { get; set; } = true;
    public GalleryStyle GalleryStyle { get; set; } = GalleryStyle.Slideshow;

    // Window placement (settings window)
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
}

internal static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WallpaperCycle");

    public static string FilePath { get; } = Path.Combine(DirectoryPath, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    Normalize(loaded);
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to load settings; using defaults", ex);
        }

        var defaults = new AppSettings();
        Save(defaults);
        return defaults;
    }

    public static void Save(AppSettings settings)
    {
        Normalize(settings);
        Directory.CreateDirectory(DirectoryPath);
        var tempPath = FilePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tempPath, FilePath, overwrite: true);

        try
        {
            StartupRegistration.Apply(settings.StartWithWindows);
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to update startup registration", ex);
        }
    }

    internal static void Normalize(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.WallpaperFolder))
            settings.WallpaperFolder = @"C:\Wallpapers";
        settings.IntervalMinutes = Math.Clamp(settings.IntervalMinutes, 1, 180);
        settings.AnimationDurationMs = Math.Clamp(settings.AnimationDurationMs, 250, 4000);
        settings.WipeAngleDegrees = double.IsFinite(settings.WipeAngleDegrees)
            ? Math.Clamp(settings.WipeAngleDegrees, 0.0, 360.0)
            : 30.0;
        settings.Buckets ??= new();
        settings.LastMonitorWallpapers ??= new();
    }
}
