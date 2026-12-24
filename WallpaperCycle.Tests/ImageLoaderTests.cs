using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WallpaperCycle.Services;
using Xunit;

namespace WallpaperCycle.Tests;

public sealed class ImageLoaderTests : IDisposable
{
    private readonly string _tempDir;

    public ImageLoaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WallpaperCycleImageTests_" + Guid.NewGuid().ToString("N"));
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

    private static BitmapSource CreateTestBitmap(int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = y * stride + x * 4;
                pixels[i + 0] = (byte)(x * 4 % 256); // B
                pixels[i + 1] = (byte)(y * 4 % 256); // G
                pixels[i + 2] = 200;                 // R
                pixels[i + 3] = 128;                 // Semi-transparent alpha to verify forced 0xFF
            }
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private string SaveBitmap(string fileName, BitmapSource bmp, BitmapEncoder encoder)
    {
        var path = Path.Combine(_tempDir, fileName);
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    [Fact]
    public void ComputeCoverRect_ExactMatch()
    {
        var rect = ImageLoader.ComputeCoverRect(1920, 1080, 1920, 1080);
        Assert.Equal((0, 0, 1920, 1080), rect);
    }

    [Fact]
    public void ComputeCoverRect_LandscapeToLandscape_SameAspect()
    {
        var rect = ImageLoader.ComputeCoverRect(3840, 2160, 1920, 1080);
        Assert.Equal((0, 0, 1920, 1080), rect);
    }

    [Fact]
    public void ComputeCoverRect_PortraitToLandscape_FillsWidthAndCropsVertically()
    {
        var rect = ImageLoader.ComputeCoverRect(1080, 1920, 1920, 1080);
        Assert.Equal(0, rect.x);
        Assert.Equal(1920, rect.width);
        Assert.True(rect.height > 1080);
        Assert.True(rect.y < 0);
    }

    [Fact]
    public void ComputeCoverRect_UltrawideTo16By9_FillsHeightAndCropsHorizontally()
    {
        var rect = ImageLoader.ComputeCoverRect(3440, 1440, 1920, 1080);
        Assert.Equal(0, rect.y);
        Assert.Equal(1080, rect.height);
        Assert.True(rect.width > 1920);
        Assert.True(rect.x < 0);
    }

    [Fact]
    public void LoadCoverBgra32_DecodesPngToExactDimensionsWithOpaqueAlpha()
    {
        var path = SaveBitmap("test.png", CreateTestBitmap(64, 48), new PngBitmapEncoder());

        var pixels = ImageLoader.LoadCoverBgra32(path, 80, 40);

        Assert.NotNull(pixels);
        Assert.Equal(80 * 40, pixels!.Length);
        foreach (var px in pixels)
            Assert.Equal(0xFFu, (px >> 24) & 0xFFu);
    }

    [Fact]
    public void LoadCoverBgra32_DecodesBmpToExactDimensionsWithOpaqueAlpha()
    {
        var path = SaveBitmap("test.bmp", CreateTestBitmap(40, 80), new BmpBitmapEncoder());

        var pixels = ImageLoader.LoadCoverBgra32(path, 60, 45);

        Assert.NotNull(pixels);
        Assert.Equal(60 * 45, pixels!.Length);
        foreach (var px in pixels)
            Assert.Equal(0xFFu, (px >> 24) & 0xFFu);
    }

    [Fact]
    public void LoadCoverBgra32_MissingFile_ReturnsNull()
    {
        var missing = Path.Combine(_tempDir, "does-not-exist.png");
        Assert.Null(ImageLoader.LoadCoverBgra32(missing, 64, 64));
        Assert.Null(ImageLoader.LoadCoverBgra32(null, 64, 64));
        Assert.Null(ImageLoader.LoadCoverBgra32("", 64, 64));
    }
}
