using System.Runtime.CompilerServices;

namespace WallpaperCycle.Services;

/// <summary>
/// Pure, deterministic, zero-allocation incremental circular iris compositor
/// operating on flat BGRA32 pixel buffers (0xAARRGGBB as uint).
/// </summary>
internal sealed class IrisCompositor
{
    public const double EdgeHalfWidth = 0.75; // ~1.5px anti-aliased ring edge [r - 0.75, r + 0.75]

    public IrisCompositor(int width, int height)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        Width = width;
        Height = height;
        CenterX = width / 2.0;
        CenterY = height / 2.0;
        MaxRadius = Math.Sqrt(CenterX * CenterX + CenterY * CenterY);
        LastRadius = double.NaN;
    }

    public int Width { get; }
    public int Height { get; }
    public double CenterX { get; }
    public double CenterY { get; }
    public double MaxRadius { get; }
    public double LastRadius { get; private set; }

    public void Reset()
    {
        LastRadius = double.NaN;
    }

    public void Render(
        ReadOnlySpan<uint> oldPixels,
        ReadOnlySpan<uint> newPixels,
        Span<uint> targetPixels,
        double radius)
    {
        var total = Width * Height;
        if (oldPixels.Length < total) throw new ArgumentException("oldPixels buffer too small.", nameof(oldPixels));
        if (newPixels.Length < total) throw new ArgumentException("newPixels buffer too small.", nameof(newPixels));
        if (targetPixels.Length < total) throw new ArgumentException("targetPixels buffer too small.", nameof(targetPixels));

        var isReset = double.IsNaN(LastRadius) || radius <= 0.0 || radius < LastRadius;
        if (isReset)
        {
            oldPixels.Slice(0, total).CopyTo(targetPixels);
            LastRadius = 0.0;
            if (radius <= 0.0)
                return;
        }

        if (radius >= MaxRadius + 1.5)
        {
            newPixels.Slice(0, total).CopyTo(targetPixels);
            LastRadius = radius;
            return;
        }

        var prevR = LastRadius;
        if (!isReset && radius == prevR)
            return;

        var rInner = Math.Max(0.0, radius - EdgeHalfWidth);
        var rOuter = radius + EdgeHalfWidth;
        var prevInner = prevR > 0.0 ? Math.Max(0.0, prevR - EdgeHalfWidth) : -1.0;

        var rInnerSq = rInner * rInner;
        var rOuterSq = rOuter * rOuter;
        var prevInnerSq = prevInner > 0.0 ? prevInner * prevInner : -1.0;

        var yMin = Math.Max(0, (int)Math.Floor(CenterY - rOuter - 0.5));
        var yMax = Math.Min(Height - 1, (int)Math.Ceiling(CenterY + rOuter - 0.5));

        var invEdgeWidth = 1.0 / (2.0 * EdgeHalfWidth);

        for (var y = yMin; y <= yMax; y++)
        {
            var dy = (y + 0.5) - CenterY;
            var dy2 = dy * dy;

            var outerSpanSq = rOuterSq - dy2;
            if (outerSpanSq <= 0.0)
                continue;

            var outerHalf = Math.Sqrt(outerSpanSq);
            var xOuterMin = Math.Max(0, (int)Math.Floor(CenterX - outerHalf - 0.5));
            var xOuterMax = Math.Min(Width - 1, (int)Math.Ceiling(CenterX + outerHalf - 0.5));

            var rowOffset = y * Width;
            var oldRow = oldPixels.Slice(rowOffset, Width);
            var newRow = newPixels.Slice(rowOffset, Width);
            var dstRow = targetPixels.Slice(rowOffset, Width);

            var innerSpanSq = rInnerSq - dy2;
            if (rInner > 0.0 && innerSpanSq > 0.0)
            {
                var innerHalf = Math.Sqrt(innerSpanSq);
                var xInnerMin = Math.Max(0, (int)Math.Ceiling(CenterX - innerHalf - 0.5));
                var xInnerMax = Math.Min(Width - 1, (int)Math.Floor(CenterX + innerHalf - 0.5));

                if (xInnerMin <= xInnerMax)
                {
                    // Left anti-aliased edge: [xOuterMin, xInnerMin - 1]
                    var leftEdgeEnd = Math.Min(xOuterMax, xInnerMin - 1);
                    if (xOuterMin <= leftEdgeEnd)
                    {
                        BlendSpan(oldRow, newRow, dstRow, xOuterMin, leftEdgeEnd, dy2, rInner, rOuter, invEdgeWidth);
                    }

                    // Right anti-aliased edge: [xInnerMax + 1, xOuterMax]
                    var rightEdgeStart = Math.Max(xOuterMin, xInnerMax + 1);
                    if (rightEdgeStart <= xOuterMax)
                    {
                        BlendSpan(oldRow, newRow, dstRow, rightEdgeStart, xOuterMax, dy2, rInner, rOuter, invEdgeWidth);
                    }

                    // Solid interior: copy only newly uncovered span(s) outside previous solid interior.
                    var prevSpanSq = prevInnerSq - dy2;
                    if (prevInner > 0.0 && prevSpanSq > 0.0)
                    {
                        var prevHalf = Math.Sqrt(prevSpanSq);
                        var xPrevMin = Math.Max(0, (int)Math.Ceiling(CenterX - prevHalf - 0.5));
                        var xPrevMax = Math.Min(Width - 1, (int)Math.Floor(CenterX + prevHalf - 0.5));

                        if (xPrevMin <= xPrevMax)
                        {
                            var leftSolidLen = Math.Min(xPrevMin, xInnerMax + 1) - xInnerMin;
                            if (leftSolidLen > 0)
                                newRow.Slice(xInnerMin, leftSolidLen).CopyTo(dstRow.Slice(xInnerMin, leftSolidLen));

                            var rightSolidStart = Math.Max(xInnerMin, xPrevMax + 1);
                            var rightSolidLen = xInnerMax - rightSolidStart + 1;
                            if (rightSolidLen > 0)
                                newRow.Slice(rightSolidStart, rightSolidLen).CopyTo(dstRow.Slice(rightSolidStart, rightSolidLen));
                        }
                        else
                        {
                            var solidLen = xInnerMax - xInnerMin + 1;
                            newRow.Slice(xInnerMin, solidLen).CopyTo(dstRow.Slice(xInnerMin, solidLen));
                        }
                    }
                    else
                    {
                        var solidLen = xInnerMax - xInnerMin + 1;
                        newRow.Slice(xInnerMin, solidLen).CopyTo(dstRow.Slice(xInnerMin, solidLen));
                    }

                    continue;
                }
            }

            // No solid interior on this row: blend entire [xOuterMin, xOuterMax].
            BlendSpan(oldRow, newRow, dstRow, xOuterMin, xOuterMax, dy2, rInner, rOuter, invEdgeWidth);
        }

        LastRadius = radius;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BlendSpan(
        ReadOnlySpan<uint> oldRow,
        ReadOnlySpan<uint> newRow,
        Span<uint> dstRow,
        int xStart,
        int xEnd,
        double dy2,
        double rInner,
        double rOuter,
        double invEdgeWidth)
    {
        for (var x = xStart; x <= xEnd; x++)
        {
            var dx = (x + 0.5) - CenterX;
            var dist = Math.Sqrt(dx * dx + dy2);

            if (dist <= rInner)
            {
                dstRow[x] = newRow[x] | 0xFF000000u;
            }
            else if (dist < rOuter)
            {
                var t = (rOuter - dist) * invEdgeWidth;
                dstRow[x] = BlendBgraOpaque(oldRow[x], newRow[x], t);
            }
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
        var r = (((oldPx >> 16) & 0xFFu) * wOld + ((newPx >> 16) & 0xFFu) * wNew + 128u) >> 8;

        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }
}
