using System.Runtime.CompilerServices;

namespace WallpaperCycle.Services;

/// <summary>
/// Zero-allocation BGRA32 transition compositor supporting Grow, Outer, Wipe, Wave, and Crossfade
/// with configurable origin point and wipe angle.
/// </summary>
internal sealed class TransitionCompositor
{
    public const double EdgeHalfWidth = 0.75;

    private readonly IrisCompositor _centerIris;
    private double _lastProgress = double.NaN;

    public TransitionCompositor(int width, int height)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        Width = width;
        Height = height;
        _centerIris = new IrisCompositor(width, height);
    }

    public int Width { get; }
    public int Height { get; }

    public void Reset()
    {
        _lastProgress = double.NaN;
        _centerIris.Reset();
    }

    public static (double originX, double originY) ResolveOrigin(
        TransitionOrigin origin,
        int width,
        int height,
        double? cursorLocalX = null,
        double? cursorLocalY = null)
    {
        var resolved = origin == TransitionOrigin.Random
            ? (TransitionOrigin)Random.Shared.Next(0, 6)
            : origin;

        return resolved switch
        {
            TransitionOrigin.TopLeft => (0.0, 0.0),
            TransitionOrigin.TopRight => (width, 0.0),
            TransitionOrigin.BottomLeft => (0.0, height),
            TransitionOrigin.BottomRight => (width, height),
            TransitionOrigin.Cursor when cursorLocalX.HasValue && cursorLocalY.HasValue =>
                (Math.Clamp(cursorLocalX.Value, 0.0, width), Math.Clamp(cursorLocalY.Value, 0.0, height)),
            _ => (width / 2.0, height / 2.0)
        };
    }

    public static TransitionType ResolveType(TransitionType type)
    {
        return type == TransitionType.Random
            ? (TransitionType)Random.Shared.Next(0, 5)
            : type;
    }

    public static double ComputeMaxRadius(int width, int height, double originX, double originY)
    {
        var dx = Math.Max(originX, width - originX);
        var dy = Math.Max(originY, height - originY);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public void Render(
        ReadOnlySpan<uint> oldPixels,
        ReadOnlySpan<uint> newPixels,
        Span<uint> targetPixels,
        TransitionType type,
        double progress,
        double originX,
        double originY,
        double wipeAngleDegrees = 30.0)
    {
        var total = Width * Height;
        if (oldPixels.Length < total) throw new ArgumentException("oldPixels buffer too small.", nameof(oldPixels));
        if (newPixels.Length < total) throw new ArgumentException("newPixels buffer too small.", nameof(newPixels));
        if (targetPixels.Length < total) throw new ArgumentException("targetPixels buffer too small.", nameof(targetPixels));

        progress = Math.Clamp(progress, 0.0, 1.0);

        if (progress <= 0.0)
        {
            oldPixels.Slice(0, total).CopyTo(targetPixels);
            _lastProgress = 0.0;
            _centerIris.Reset();
            return;
        }

        if (progress >= 1.0)
        {
            newPixels.Slice(0, total).CopyTo(targetPixels);
            _lastProgress = 1.0;
            return;
        }

        var resolvedType = type == TransitionType.Random ? TransitionType.Grow : type;

        switch (resolvedType)
        {
            case TransitionType.Grow:
                if (Math.Abs(originX - Width / 2.0) < 0.01 && Math.Abs(originY - Height / 2.0) < 0.01)
                {
                    _centerIris.Render(oldPixels, newPixels, targetPixels, progress * _centerIris.MaxRadius);
                }
                else
                {
                    RenderRadial(oldPixels, newPixels, targetPixels, progress, originX, originY, inverted: false);
                }
                break;

            case TransitionType.Outer:
                RenderRadial(oldPixels, newPixels, targetPixels, progress, originX, originY, inverted: true);
                break;

            case TransitionType.Wipe:
                RenderWipeOrWave(oldPixels, newPixels, targetPixels, progress, wipeAngleDegrees, waveAmplitude: 0.0);
                break;

            case TransitionType.Wave:
                var amp = Math.Max(14.0, Math.Min(Width, Height) * 0.032);
                RenderWipeOrWave(oldPixels, newPixels, targetPixels, progress, wipeAngleDegrees, waveAmplitude: amp);
                break;

            case TransitionType.Crossfade:
                RenderCrossfade(oldPixels, newPixels, targetPixels, progress);
                break;
        }

        _lastProgress = progress;
    }

    private void RenderRadial(
        ReadOnlySpan<uint> oldPixels,
        ReadOnlySpan<uint> newPixels,
        Span<uint> targetPixels,
        double progress,
        double originX,
        double originY,
        bool inverted)
    {
        var maxR = ComputeMaxRadius(Width, Height, originX, originY);
        var radius = inverted ? (1.0 - progress) * maxR : progress * maxR;

        var rInner = Math.Max(0.0, radius - EdgeHalfWidth);
        var rOuter = radius + EdgeHalfWidth;
        var rInnerSq = rInner * rInner;
        var rOuterSq = rOuter * rOuter;
        var invEdge = 1.0 / (2.0 * EdgeHalfWidth);

        // For inverted (Outer), newPixels is OUTSIDE radius and oldPixels is INSIDE radius.
        var insideSrc = inverted ? oldPixels : newPixels;
        var outsideSrc = inverted ? newPixels : oldPixels;

        var isFirst = double.IsNaN(_lastProgress);
        if (isFirst)
        {
            oldPixels.Slice(0, Width * Height).CopyTo(targetPixels);
        }

        for (var y = 0; y < Height; y++)
        {
            var dy = (y + 0.5) - originY;
            var dy2 = dy * dy;
            var rowOffset = y * Width;
            var inRow = insideSrc.Slice(rowOffset, Width);
            var outRow = outsideSrc.Slice(rowOffset, Width);
            var dstRow = targetPixels.Slice(rowOffset, Width);

            var outerSpanSq = rOuterSq - dy2;
            if (outerSpanSq <= 0.0)
            {
                outRow.CopyTo(dstRow);
                continue;
            }

            var outerHalf = Math.Sqrt(outerSpanSq);
            var xOuterMin = Math.Max(0, (int)Math.Floor(originX - outerHalf - 0.5));
            var xOuterMax = Math.Min(Width - 1, (int)Math.Ceiling(originX + outerHalf - 0.5));

            if (xOuterMin > 0)
                outRow.Slice(0, xOuterMin).CopyTo(dstRow.Slice(0, xOuterMin));
            if (xOuterMax < Width - 1)
                outRow.Slice(xOuterMax + 1).CopyTo(dstRow.Slice(xOuterMax + 1));

            var innerSpanSq = rInnerSq - dy2;
            if (rInner > 0.0 && innerSpanSq > 0.0)
            {
                var innerHalf = Math.Sqrt(innerSpanSq);
                var xInnerMin = Math.Max(0, (int)Math.Ceiling(originX - innerHalf - 0.5));
                var xInnerMax = Math.Min(Width - 1, (int)Math.Floor(originX + innerHalf - 0.5));

                if (xInnerMin <= xInnerMax)
                {
                    var leftEnd = Math.Min(xOuterMax, xInnerMin - 1);
                    if (xOuterMin <= leftEnd)
                        BlendRadialSpan(outRow, inRow, dstRow, xOuterMin, leftEnd, originX, dy2, rInner, rOuter, invEdge);

                    inRow.Slice(xInnerMin, xInnerMax - xInnerMin + 1).CopyTo(dstRow.Slice(xInnerMin, xInnerMax - xInnerMin + 1));

                    var rightStart = Math.Max(xOuterMin, xInnerMax + 1);
                    if (rightStart <= xOuterMax)
                        BlendRadialSpan(outRow, inRow, dstRow, rightStart, xOuterMax, originX, dy2, rInner, rOuter, invEdge);

                    continue;
                }
            }

            BlendRadialSpan(outRow, inRow, dstRow, xOuterMin, xOuterMax, originX, dy2, rInner, rOuter, invEdge);
        }
    }

    private void RenderWipeOrWave(
        ReadOnlySpan<uint> oldPixels,
        ReadOnlySpan<uint> newPixels,
        Span<uint> targetPixels,
        double progress,
        double angleDegrees,
        double waveAmplitude)
    {
        var rad = angleDegrees * (Math.PI / 180.0);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var cx = Width / 2.0;
        var cy = Height / 2.0;

        // Maximum projection distance from center to corners along (cos, sin)
        var halfExtent = Math.Abs(cx * cos) + Math.Abs(cy * sin) + waveAmplitude + 2.0;
        var sweepPos = -halfExtent + progress * (2.0 * halfExtent);

        const double edgeHalf = 1.25;
        const double invEdge = 1.0 / (2.0 * edgeHalf);
        var waveFreq = waveAmplitude > 0.0 ? (Math.PI * 2.0 * 3.0) / Math.Max(Width, Height) : 0.0;
        var wavePhase = progress * Math.PI * 2.5;

        for (var y = 0; y < Height; y++)
        {
            var dy = (y + 0.5) - cy;
            var rowOffset = y * Width;
            var oldRow = oldPixels.Slice(rowOffset, Width);
            var newRow = newPixels.Slice(rowOffset, Width);
            var dstRow = targetPixels.Slice(rowOffset, Width);

            if (waveAmplitude == 0.0 && Math.Abs(cos) > 1e-6)
            {
                // Exact analytical horizontal split for fast Wipe.
                // Solve: dx * cos + dy * sin = sweepPos +/- edgeHalf
                var xCenter = cx + (sweepPos - dy * sin) / cos;
                var halfBandX = edgeHalf / Math.Abs(cos);
                var rawMin = (int)Math.Floor(xCenter - halfBandX - 0.5);
                var rawMax = (int)Math.Ceiling(xCenter + halfBandX - 0.5);

                if (rawMax < 0)
                {
                    (cos > 0.0 ? oldRow : newRow).CopyTo(dstRow);
                    continue;
                }
                if (rawMin >= Width)
                {
                    (cos > 0.0 ? newRow : oldRow).CopyTo(dstRow);
                    continue;
                }

                var xBandMin = Math.Clamp(rawMin, 0, Width - 1);
                var xBandMax = Math.Clamp(rawMax, 0, Width - 1);

                if (cos > 0.0)
                {
                    if (xBandMin > 0)
                        newRow.Slice(0, xBandMin).CopyTo(dstRow.Slice(0, xBandMin));
                    if (xBandMax < Width - 1)
                        oldRow.Slice(xBandMax + 1).CopyTo(dstRow.Slice(xBandMax + 1));
                }
                else
                {
                    if (xBandMin > 0)
                        oldRow.Slice(0, xBandMin).CopyTo(dstRow.Slice(0, xBandMin));
                    if (xBandMax < Width - 1)
                        newRow.Slice(xBandMax + 1).CopyTo(dstRow.Slice(xBandMax + 1));
                }

                for (var x = xBandMin; x <= xBandMax; x++)
                {
                    var dx = (x + 0.5) - cx;
                    var dist = (dx * cos + dy * sin) - sweepPos;
                    var t = (edgeHalf - dist) * invEdge;
                    dstRow[x] = BlendBgraOpaque(oldRow[x], newRow[x], t);
                }
            }
            else if (waveAmplitude == 0.0)
            {
                // Pure vertical wipe (cos ~ 0)
                var dist = dy * sin - sweepPos;
                if (dist <= -edgeHalf)
                    newRow.CopyTo(dstRow);
                else if (dist >= edgeHalf)
                    oldRow.CopyTo(dstRow);
                else
                {
                    var t = (edgeHalf - dist) * invEdge;
                    for (var x = 0; x < Width; x++)
                        dstRow[x] = BlendBgraOpaque(oldRow[x], newRow[x], t);
                }
            }
            else
            {
                // Wave transition: fast reject rows completely before or after the wave band
                var rowMinProj = Math.Min(-cx * cos, cx * cos) + dy * sin;
                var rowMaxProj = Math.Max(-cx * cos, cx * cos) + dy * sin;
                var bandPad = waveAmplitude + edgeHalf;

                if (rowMaxProj + bandPad <= sweepPos)
                {
                    newRow.CopyTo(dstRow);
                    continue;
                }
                if (rowMinProj - bandPad >= sweepPos)
                {
                    oldRow.CopyTo(dstRow);
                    continue;
                }

                for (var x = 0; x < Width; x++)
                {
                    var dx = (x + 0.5) - cx;
                    var proj = dx * cos + dy * sin;
                    var perp = -dx * sin + dy * cos;
                    var waveOffset = Math.Sin(perp * waveFreq + wavePhase) * waveAmplitude;
                    var dist = (proj + waveOffset) - sweepPos;

                    if (dist <= -edgeHalf)
                        dstRow[x] = newRow[x] | 0xFF000000u;
                    else if (dist >= edgeHalf)
                        dstRow[x] = oldRow[x] | 0xFF000000u;
                    else
                        dstRow[x] = BlendBgraOpaque(oldRow[x], newRow[x], (edgeHalf - dist) * invEdge);
                }
            }
        }
    }

    private void RenderCrossfade(
        ReadOnlySpan<uint> oldPixels,
        ReadOnlySpan<uint> newPixels,
        Span<uint> targetPixels,
        double progress)
    {
        var wNew = (uint)Math.Round(progress * 256.0);
        var wOld = 256u - wNew;
        var total = Width * Height;

        for (var i = 0; i < total; i++)
        {
            var o = oldPixels[i];
            var n = newPixels[i];
            var b = ((o & 0xFFu) * wOld + (n & 0xFFu) * wNew + 128u) >> 8;
            var g = (((o >> 8) & 0xFFu) * wOld + ((n >> 8) & 0xFFu) * wNew + 128u) >> 8;
            var r = (((o >> 16) & 0xFFu) * wOld + ((n >> 16) & 0xFFu) * wNew + 128u) >> 8;
            targetPixels[i] = 0xFF000000u | (r << 16) | (g << 8) | b;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendRadialSpan(
        ReadOnlySpan<uint> outRow,
        ReadOnlySpan<uint> inRow,
        Span<uint> dstRow,
        int xStart,
        int xEnd,
        double originX,
        double dy2,
        double rInner,
        double rOuter,
        double invEdge)
    {
        for (var x = xStart; x <= xEnd; x++)
        {
            var dx = (x + 0.5) - originX;
            var dist = Math.Sqrt(dx * dx + dy2);

            if (dist <= rInner)
                dstRow[x] = inRow[x] | 0xFF000000u;
            else if (dist >= rOuter)
                dstRow[x] = outRow[x] | 0xFF000000u;
            else
                dstRow[x] = BlendBgraOpaque(outRow[x], inRow[x], (rOuter - dist) * invEdge);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint BlendBgraOpaque(uint oldPx, uint newPx, double t)
    {
        if (t <= 0.0) return oldPx | 0xFF000000u;
        if (t >= 1.0) return newPx | 0xFF000000u;

        var wNew = (uint)Math.Round(t * 256.0);
        var wOld = 256u - wNew;

        var b = ((oldPx & 0xFFu) * wOld + (newPx & 0xFFu) * wNew + 128u) >> 8;
        var g = (((oldPx >> 8) & 0xFFu) * wOld + ((newPx >> 8) & 0xFFu) * wNew + 128u) >> 8;
        var r = (((oldPx >> 16) & 0xFFu) * wOld + ((nPx(newPx) >> 16) & 0xFFu) * wNew + 128u) >> 8;

        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint nPx(uint px) => px;
}
