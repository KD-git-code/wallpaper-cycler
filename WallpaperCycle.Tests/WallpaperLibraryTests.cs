using System.IO;
using WallpaperCycle.Services;
using Xunit;

namespace WallpaperCycle.Tests;

public sealed class WallpaperLibraryTests : IDisposable
{
    private readonly string _tempDir;

    public WallpaperLibraryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WallpaperCycleTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore cleanup failures in temp directory.
        }
    }

    private string CreateDummyFile(string name)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        return path;
    }

    [Fact]
    public void GetAll_EnumeratesSupportedExtensionsAndIgnoresUnsupported()
    {
        var webp = CreateDummyFile("a.webp");
        var png = CreateDummyFile("b.png");
        var jpg = CreateDummyFile("c.jpg");
        var jpeg = CreateDummyFile("d.jpeg");
        var bmp = CreateDummyFile("e.bmp");
        var jfif = CreateDummyFile("f.jfif");
        var tif = CreateDummyFile("g.tif");
        var tiff = CreateDummyFile("h.tiff");
        CreateDummyFile("ignore.txt");
        CreateDummyFile("ignore.gif");
        CreateDummyFile("ignore.svg");

        var library = new WallpaperLibrary(new AppSettings { WallpaperFolder = _tempDir });
        var all = library.GetAll();

        Assert.Equal(8, all.Count);
        Assert.Contains(webp, all);
        Assert.Contains(png, all);
        Assert.Contains(jpg, all);
        Assert.Contains(jpeg, all);
        Assert.Contains(bmp, all);
        Assert.Contains(jfif, all);
        Assert.Contains(tif, all);
        Assert.Contains(tiff, all);
        Assert.DoesNotContain(all, p => p.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(all, p => p.EndsWith(".gif", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PickNext_Sequential_WrapsAroundProperly()
    {
        var a = CreateDummyFile("01.png");
        var b = CreateDummyFile("02.jpg");
        var c = CreateDummyFile("03.webp");

        var library = new WallpaperLibrary(new AppSettings { WallpaperFolder = _tempDir, Shuffle = false });

        Assert.Equal(a, library.PickNext(null));
        Assert.Equal(b, library.PickNext(a));
        Assert.Equal(c, library.PickNext(b));
        Assert.Equal(a, library.PickNext(c));
    }

    [Fact]
    public void PickNext_Shuffle_NeverRepeatsCurrentWhenCountAtLeastTwo()
    {
        var a = CreateDummyFile("01.png");
        var b = CreateDummyFile("02.png");

        var library = new WallpaperLibrary(new AppSettings { WallpaperFolder = _tempDir, Shuffle = true });

        var current = a;
        for (var i = 0; i < 50; i++)
        {
            var next = library.PickNext(current);
            Assert.NotNull(next);
            Assert.False(WallpaperLibrary.PathsEqual(current, next));
            current = next!;
        }
    }

    [Fact]
    public void PickNext_SingleImageFolder_ReturnsThatImage()
    {
        var only = CreateDummyFile("only.png");
        var library = new WallpaperLibrary(new AppSettings { WallpaperFolder = _tempDir, Shuffle = true });

        Assert.Equal(only, library.PickNext(null));
        Assert.Equal(only, library.PickNext(only));
    }

    [Fact]
    public void PickNext_EmptyFolder_ReturnsNull()
    {
        var library = new WallpaperLibrary(new AppSettings { WallpaperFolder = _tempDir, Shuffle = false });
        Assert.Null(library.PickNext(null));
        Assert.Null(library.PickNext(Path.Combine(_tempDir, "missing.png")));
    }

    [Fact]
    public void PathsEqual_HandlesCaseRelativeSegmentsNullEmptyAndMalformed()
    {
        var basePath = Path.Combine(_tempDir, "sub", "..", "img.png");
        var normalized = Path.Combine(_tempDir, "IMG.PNG");

        Assert.True(WallpaperLibrary.PathsEqual(basePath, normalized));
        Assert.True(WallpaperLibrary.PathsEqual(normalized.ToLowerInvariant(), normalized.ToUpperInvariant()));
        Assert.False(WallpaperLibrary.PathsEqual(null, normalized));
        Assert.False(WallpaperLibrary.PathsEqual(normalized, null));
        Assert.False(WallpaperLibrary.PathsEqual("", "   "));
        Assert.False(WallpaperLibrary.PathsEqual(null, null));

        // Malformed paths with illegal characters should not throw.
        var badA = "C:\\bad|path\\file?.png";
        var badB = "c:\\bad|path\\FILE?.png";
        Assert.True(WallpaperLibrary.PathsEqual(badA, badB));
        Assert.False(WallpaperLibrary.PathsEqual(badA, "C:\\other|path.png"));
    }
}
