namespace WallpaperCycle.Services;

public enum TransitionType
{
    Grow = 0,
    Outer = 1,
    Wipe = 2,
    Wave = 3,
    Crossfade = 4,
    Random = 5
}

public enum TransitionOrigin
{
    Center = 0,
    Cursor = 1,
    TopLeft = 2,
    TopRight = 3,
    BottomLeft = 4,
    BottomRight = 5,
    Random = 6
}

public enum GalleryStyle
{
    Slideshow = 0,
    Grid = 1
}

public sealed class WallpaperBucket
{
    public string Name { get; set; } = string.Empty;
    public List<string> Paths { get; set; } = new();
}

public readonly record struct TransitionOptions(
    TransitionType Type,
    TransitionOrigin Origin,
    double WipeAngleDegrees = 30.0)
{
    public static TransitionOptions Default => new(TransitionType.Grow, TransitionOrigin.Center, 30.0);
}
