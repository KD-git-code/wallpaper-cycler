using WallpaperCycle.Services;
using Xunit;

namespace WallpaperCycle.Tests;

public sealed class TransitionCompositorTests
{
    private static uint[] MakeSolid(int width, int height, uint color)
    {
        var buffer = new uint[width * height];
        buffer.AsSpan().Fill(color);
        return buffer;
    }

    [Theory]
    [InlineData(TransitionType.Grow)]
    [InlineData(TransitionType.Outer)]
    [InlineData(TransitionType.Wipe)]
    [InlineData(TransitionType.Wave)]
    [InlineData(TransitionType.Crossfade)]
    public void Render_ProgressZero_OutputsAllOldPixels(TransitionType type)
    {
        const int w = 80;
        const int h = 60;
        var oldPx = MakeSolid(w, h, 0xFF102030u);
        var newPx = MakeSolid(w, h, 0xFFD0E0F0u);
        var target = new uint[w * h];

        var compositor = new TransitionCompositor(w, h);
        compositor.Render(oldPx, newPx, target, type, 0.0, w / 2.0, h / 2.0);

        Assert.Equal(oldPx, target);
    }

    [Theory]
    [InlineData(TransitionType.Grow)]
    [InlineData(TransitionType.Outer)]
    [InlineData(TransitionType.Wipe)]
    [InlineData(TransitionType.Wave)]
    [InlineData(TransitionType.Crossfade)]
    public void Render_ProgressOne_OutputsAllNewPixels(TransitionType type)
    {
        const int w = 80;
        const int h = 60;
        var oldPx = MakeSolid(w, h, 0xFF102030u);
        var newPx = MakeSolid(w, h, 0xFFD0E0F0u);
        var target = new uint[w * h];

        var compositor = new TransitionCompositor(w, h);
        compositor.Render(oldPx, newPx, target, type, 1.0, w / 2.0, h / 2.0);

        Assert.Equal(newPx, target);
    }

    [Theory]
    [InlineData(TransitionType.Grow)]
    [InlineData(TransitionType.Outer)]
    [InlineData(TransitionType.Wipe)]
    [InlineData(TransitionType.Wave)]
    [InlineData(TransitionType.Crossfade)]
    public void Render_ProgressHalf_ProducesMixWithOpaqueAlpha(TransitionType type)
    {
        const int w = 80;
        const int h = 60;
        const uint oldColor = 0xFF000000u;
        const uint newColor = 0xFFFFFFFFu;
        var oldPx = MakeSolid(w, h, oldColor);
        var newPx = MakeSolid(w, h, newColor);
        var target = new uint[w * h];

        var compositor = new TransitionCompositor(w, h);
        compositor.Render(oldPx, newPx, target, type, 0.5, w / 2.0, h / 2.0);

        var anyOld = false;
        var anyNew = false;
        var anyMid = false;

        foreach (var px in target)
        {
            Assert.Equal(0xFFu, (px >> 24) & 0xFFu);
            if (px == oldColor) anyOld = true;
            else if (px == newColor) anyNew = true;
            else anyMid = true;
        }

        if (type == TransitionType.Crossfade)
        {
            Assert.True(anyMid, "Expected Crossfade at progress 0.5 to blend pixels between old and new.");
        }
        else
        {
            Assert.True(anyOld && anyNew, $"Expected {type} at progress 0.5 to contain both old and new pixels.");
        }
    }

    [Fact]
    public void ResolveOrigin_ReturnsExpectedCoordinates()
    {
        const int w = 1920;
        const int h = 1080;

        Assert.Equal((960.0, 540.0), TransitionCompositor.ResolveOrigin(TransitionOrigin.Center, w, h));
        Assert.Equal((0.0, 0.0), TransitionCompositor.ResolveOrigin(TransitionOrigin.TopLeft, w, h));
        Assert.Equal((1920.0, 0.0), TransitionCompositor.ResolveOrigin(TransitionOrigin.TopRight, w, h));
        Assert.Equal((0.0, 1080.0), TransitionCompositor.ResolveOrigin(TransitionOrigin.BottomLeft, w, h));
        Assert.Equal((1920.0, 1080.0), TransitionCompositor.ResolveOrigin(TransitionOrigin.BottomRight, w, h));

        Assert.Equal((500.0, 300.0), TransitionCompositor.ResolveOrigin(TransitionOrigin.Cursor, w, h, 500.0, 300.0));
        Assert.Equal((0.0, 0.0), TransitionCompositor.ResolveOrigin(TransitionOrigin.Cursor, w, h, -50.0, -25.0));
        Assert.Equal((1920.0, 1080.0), TransitionCompositor.ResolveOrigin(TransitionOrigin.Cursor, w, h, 5000.0, 3000.0));
    }

    [Theory]
    [InlineData(TransitionType.Wipe)]
    [InlineData(TransitionType.Wave)]
    public void Render_WipeAndWave_ExtremeProgressAndAngles_DoNotThrow(TransitionType type)
    {
        const int w = 120;
        const int h = 80;
        var oldPx = MakeSolid(w, h, 0xFF102030u);
        var newPx = MakeSolid(w, h, 0xFFD0E0F0u);
        var target = new uint[w * h];
        var compositor = new TransitionCompositor(w, h);

        double[] progresses = [0.001, 0.01, 0.5, 0.99, 0.999];
        double[] angles = [0, 30, 45, 90, 135, 180, 270];

        foreach (var angle in angles)
        {
            compositor.Reset();
            foreach (var p in progresses)
            {
                compositor.Render(oldPx, newPx, target, type, p, w / 2.0, h / 2.0, angle);
                Assert.Equal(0xFFu, (target[0] >> 24) & 0xFFu);
                Assert.Equal(0xFFu, (target[target.Length - 1] >> 24) & 0xFFu);
            }
        }
    }
}
