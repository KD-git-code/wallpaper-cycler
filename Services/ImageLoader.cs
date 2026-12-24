using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WallpaperCycle.Services;

internal static class ImageLoader
{
    /// <summary>
    /// Computes the aspect-fill ("cover") placement rectangle of a source image inside
    /// a destination viewport. Returned width &gt;= dstW and height &gt;= dstH, with x &lt;= 0 and y &lt;= 0
    /// representing the centered offset relative to the destination origin.
    /// </summary>
    public static (int x, int y, int width, int height) ComputeCoverRect(int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW <= 0) throw new ArgumentOutOfRangeException(nameof(srcW));
        if (srcH <= 0) throw new ArgumentOutOfRangeException(nameof(srcH));
        if (dstW <= 0) throw new ArgumentOutOfRangeException(nameof(dstW));
        if (dstH <= 0) throw new ArgumentOutOfRangeException(nameof(dstH));

        var scale = Math.Max((double)dstW / srcW, (double)dstH / srcH);
        var width = Math.Max(dstW, (int)Math.Round(srcW * scale));
        var height = Math.Max(dstH, (int)Math.Round(srcH * scale));
        var x = (dstW - width) / 2;
        var y = (dstH - height) / 2;
        return (x, y, width, height);
    }

    /// <summary>
    /// Decodes an image file via WPF/WIC (supporting JPG, PNG, BMP, TIFF, JFIF, and WebP)
    /// off the UI thread, aspect-fill scales and center-crops it to <paramref name="dstW"/>x<paramref name="dstH"/>,
    /// and returns a flat BGRA32 pixel buffer with every pixel's alpha byte set to 255 (0xFF).
    /// Returns null if the file is missing or cannot be decoded.
    /// </summary>
    public static uint[]? LoadCoverBgra32(string? path, int dstW, int dstH)
    {
        if (dstW <= 0 || dstH <= 0)
            return null;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Logger.Warn($"Image path missing: '{path}'");
            return null;
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
            {
                Logger.Warn($"Image has no frames: '{path}'");
                return null;
            }

            BitmapSource source = decoder.Frames[0];
            var srcW = source.PixelWidth;
            var srcH = source.PixelHeight;
            if (srcW <= 0 || srcH <= 0)
            {
                Logger.Warn($"Image has invalid dimensions {srcW}x{srcH}: '{path}'");
                return null;
            }

            var (_, _, scaledW, scaledH) = ComputeCoverRect(srcW, srcH, dstW, dstH);

            if (scaledW != srcW || scaledH != srcH)
            {
                var sx = (double)scaledW / srcW;
                var sy = (double)scaledH / srcH;
                var transformed = new TransformedBitmap(source, new ScaleTransform(sx, sy));

                // Guard against WIC rounding producing a 1px smaller bitmap than requested.
                if (transformed.PixelWidth < dstW || transformed.PixelHeight < dstH)
                {
                    sx = (double)(Math.Max(scaledW, dstW) + 1) / srcW;
                    sy = (double)(Math.Max(scaledH, dstH) + 1) / srcH;
                    transformed = new TransformedBitmap(source, new ScaleTransform(sx, sy));
                }

                source = transformed;
            }

            var cropX = Math.Clamp((source.PixelWidth - dstW) / 2, 0, Math.Max(0, source.PixelWidth - dstW));
            var cropY = Math.Clamp((source.PixelHeight - dstH) / 2, 0, Math.Max(0, source.PixelHeight - dstH));
            var cropW = Math.Min(dstW, source.PixelWidth);
            var cropH = Math.Min(dstH, source.PixelHeight);

            if (cropX != 0 || cropY != 0 || cropW != source.PixelWidth || cropH != source.PixelHeight)
            {
                source = new CroppedBitmap(source, new Int32Rect(cropX, cropY, cropW, cropH));
            }

            if (source.Format != PixelFormats.Bgra32)
            {
                source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            }

            var pixels = new uint[dstW * dstH];
            source.CopyPixels(pixels, dstW * 4, 0);

            // Force opaque alpha (0xFF) once at load time.
            for (var i = 0; i < pixels.Length; i++)
            {
                pixels[i] |= 0xFF000000u;
            }

            Logger.Info($"Decoded '{Path.GetFileName(path)}' ({srcW}x{srcH}) -> {dstW}x{dstH}");
            return pixels;
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to decode image " + path, ex);
            return null;
        }
    }

    /// <summary>
    /// Creates a solid opaque BGRA32 buffer (default black, 0xFF000000).
    /// </summary>
    public static uint[] CreateSolidBgra32(int width, int height, uint bgra = 0xFF000000u)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        var pixels = new uint[width * height];
        Array.Fill(pixels, bgra | 0xFF000000u);
        return pixels;
    }
}
