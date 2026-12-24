using WallpaperCycle.Services;
using Xunit;

namespace WallpaperCycle.Tests;

public sealed class IrisCompositorTests
{
    private static uint[] MakeSolidBuffer(int width, int height, uint color)
    {
        var buffer = new uint[width * height];
        buffer.AsSpan().Fill(color);
        return buffer;
    }

    private static uint[] MakePatternBuffer(int width, int height, byte seed)
    {
        var buffer = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var r = (byte)((x * 7 + y * 3 + seed) & 0xFF);
                var g = (byte)((x * 5 + y * 11 + seed * 2) & 0xFF);
                var b = (byte)((x * 13 + y * 2 + seed * 3) & 0xFF);
                buffer[y * width + x] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
            }
        }
        return buffer;
    }

    private static int MaxChannelDiff(uint a, uint b)
    {
        var da = Math.Abs((int)((a >> 24) & 0xFF) - (int)((b >> 24) & 0xFF));
        var dr = Math.Abs((int)((a >> 16) & 0xFF) - (int)((b >> 16) & 0xFF));
        var dg = Math.Abs((int)((a >> 8) & 0xFF) - (int)((b >> 8) & 0xFF));
        var db = Math.Abs((int)(a & 0xFF) - (int)(b & 0xFF));
        return Math.Max(Math.Max(da, dr), Math.Max(dg, db));
    }

    [Fact]
    public void Render_RadiusZero_OutputsAllOldPixels()
    {
        const int w = 64;
        const int h = 48;
        var oldPx = MakePatternBuffer(w, h, 17);
        var newPx = MakePatternBuffer(w, h, 193);
        var target = new uint[w * h];

        var compositor = new IrisCompositor(w, h);
        compositor.Render(oldPx, newPx, target, 0);

        Assert.Equal(oldPx, target);
        Assert.Equal(0, compositor.LastRadius);
    }

    [Fact]
    public void Render_RadiusPastMaxPlusTwo_OutputsAllNewPixels()
    {
        const int w = 64;
        const int h = 48;
        var oldPx = MakePatternBuffer(w, h, 17);
        var newPx = MakePatternBuffer(w, h, 193);
        var target = new uint[w * h];

        var compositor = new IrisCompositor(w, h);
        compositor.Render(oldPx, newPx, target, compositor.MaxRadius + 2.0);

        Assert.Equal(newPx, target);
    }

    [Fact]
    public void Render_IncrementalExpansionAcrossTenSteps_MatchesFreshRender()
    {
        const int w = 120;
        const int h = 80;
        var oldPx = MakePatternBuffer(w, h, 11);
        var newPx = MakePatternBuffer(w, h, 149);
        var incrementalTarget = new uint[w * h];
        var freshTarget = new uint[w * h];

        var incremental = new IrisCompositor(w, h);
        var maxR = incremental.MaxRadius;

        for (var step = 1; step <= 10; step++)
        {
            var r = maxR * step / 10.0;
            incremental.Render(oldPx, newPx, incrementalTarget, r);

            var fresh = new IrisCompositor(w, h);
            fresh.Render(oldPx, newPx, freshTarget, r);

            for (var i = 0; i < incrementalTarget.Length; i++)
            {
                var diff = MaxChannelDiff(incrementalTarget[i], freshTarget[i]);
                Assert.True(diff <= 1, $"Step {step} pixel {i} differed by {diff} (inc=0x{incrementalTarget[i]:X8}, fresh=0x{freshTarget[i]:X8})");
            }
        }
    }

    [Fact]
    public void Render_CenterBecomesNewImmediately_CornerStaysOldUntilReached()
    {
        const int w = 80;
        const int h = 60;
        const uint oldColor = 0xFF102030u;
        const uint newColor = 0xFFD0E0F0u;
        var oldPx = MakeSolidBuffer(w, h, oldColor);
        var newPx = MakeSolidBuffer(w, h, newColor);
        var target = new uint[w * h];

        var compositor = new IrisCompositor(w, h);
        var cx = (int)Math.Clamp(Math.Round(compositor.CenterX), 0, w - 1);
        var cy = (int)Math.Clamp(Math.Round(compositor.CenterY), 0, h - 1);
        var centerIdx = cy * w + cx;

        compositor.Render(oldPx, newPx, target, 2.0);
        Assert.Equal(newColor, target[centerIdx]);
        Assert.Equal(oldColor, target[0]);

        compositor.Render(oldPx, newPx, target, compositor.MaxRadius + 2.0);
        Assert.Equal(newColor, target[0]);
        Assert.Equal(newColor, target[w * h - 1]);
    }

    [Fact]
    public void Render_EdgeAntiAliasing_ProducesIntermediateRgbAndOpaqueAlpha()
    {
        const int w = 100;
        const int h = 100;
        const uint oldColor = 0xFF000000u;
        const uint newColor = 0xFFFFFFFFu;
        var oldPx = MakeSolidBuffer(w, h, oldColor);
        var newPx = MakeSolidBuffer(w, h, newColor);
        var target = new uint[w * h];

        var compositor = new IrisCompositor(w, h);
        compositor.Render(oldPx, newPx, target, 25.3);

        var foundIntermediate = false;
        for (var i = 0; i < target.Length; i++)
        {
            var px = target[i];
            Assert.Equal(0xFFu, (px >> 24) & 0xFFu);

            var r = (px >> 16) & 0xFFu;
            var g = (px >> 8) & 0xFFu;
            var b = px & 0xFFu;
            if (r > 0 && r < 255 && g > 0 && g < 255 && b > 0 && b < 255)
            {
                foundIntermediate = true;
            }
        }

        Assert.True(foundIntermediate, "Expected at least one anti-aliased boundary pixel with intermediate RGB.");
    }

    [Theory]
    [InlineData(101, 77)]
    [InlineData(4, 4)]
    public void Render_EdgeDimensions_AndShrinkingRadiusResetsProperly(int w, int h)
    {
        var oldPx = MakeSolidBuffer(w, h, 0xFF224466u);
        var newPx = MakeSolidBuffer(w, h, 0xFFEECCAAu);
        var target = new uint[w * h];

        var compositor = new IrisCompositor(w, h);
        compositor.Render(oldPx, newPx, target, compositor.MaxRadius + 2.0);
        Assert.Equal(newPx, target);

        // Shrinking radius must reset to oldPixels first before applying the smaller radius.
        var smallerRadius = Math.Max(0.0, compositor.MaxRadius * 0.25);
        compositor.Render(oldPx, newPx, target, smallerRadius);

        var fresh = new IrisCompositor(w, h);
        var freshTarget = new uint[w * h];
        fresh.Render(oldPx, newPx, freshTarget, smallerRadius);

        Assert.Equal(freshTarget, target);

        // Radius 0 resets completely back to old pixels.
        compositor.Render(oldPx, newPx, target, 0.0);
        Assert.Equal(oldPx, target);
    }

    [Fact]
    public void Render_MidFlightInterruptedTransition_BlendsFromMidFrameToNewImageAndEndsAt100PercentC()
    {
        const int w = 100;
        const int h = 80;
        var aPx = MakeSolidBuffer(w, h, 0xFF102030u);
        var bPx = MakeSolidBuffer(w, h, 0xFF4080C0u);
        var cPx = MakeSolidBuffer(w, h, 0xFFE0A020u);
        var target = new uint[w * h];

        var compositor = new IrisCompositor(w, h);
        var maxR = compositor.MaxRadius;

        // Start transition A -> B and stop mid-flight at 50% radius.
        compositor.Render(aPx, bPx, target, maxR * 0.5);
        var midPixels = (uint[])target.Clone();

        // Sanity check: mid-frame contains both B (center) and A (corner).
        var cx = (int)Math.Clamp(Math.Round(compositor.CenterX), 0, w - 1);
        var cy = (int)Math.Clamp(Math.Round(compositor.CenterY), 0, h - 1);
        Assert.Equal(bPx[0], midPixels[cy * w + cx]);
        Assert.Equal(aPx[0], midPixels[0]);

        // Interrupt: reset compositor and transition midPixels -> C across steps to MaxRadius + 2.
        compositor.Reset();
        var sawMidStateInCorner = false;
        var sawNewStateInCenter = false;
        for (var step = 1; step <= 5; step++)
        {
            var r = step == 5 ? maxR + 2.0 : maxR * step / 5.0;
            compositor.Render(midPixels, cPx, target, r);

            if (step == 1)
            {
                sawNewStateInCenter = target[cy * w + cx] == cPx[0];
                sawMidStateInCorner = target[0] == midPixels[0];
            }

            foreach (var px in target)
                Assert.Equal(0xFFu, (px >> 24) & 0xFFu);
        }

        Assert.True(sawNewStateInCenter, "Expected center to transition to C early during interrupted transition.");
        Assert.True(sawMidStateInCorner, "Expected corner to retain midPixels (A) until the new iris reaches it.");
        Assert.Equal(cPx, target);
    }
}
