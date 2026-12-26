using WallpaperCycle.Services;
using Xunit;

namespace WallpaperCycle.Tests;

public sealed class IpcCommandTests
{
    [Theory]
    [InlineData("next", "next")]
    [InlineData("--now", "next")]
    [InlineData("prev", "prev")]
    [InlineData("pin", "pin")]
    [InlineData("unpin", "unpin")]
    [InlineData("pause", "pause")]
    [InlineData("resume", "resume")]
    [InlineData("gallery", "gallery")]
    [InlineData("status", "status")]
    public void ParseArgs_SimpleActions(string arg, string expectedAction)
    {
        var cmd = IpcService.ParseArgs([arg]);
        Assert.NotNull(cmd);
        Assert.Equal(expectedAction, cmd!.Action);
        Assert.Null(cmd.Path);
    }

    [Fact]
    public void ParseArgs_SetWithOptions()
    {
        var cmd = IpcService.ParseArgs([
            "set",
            @"C:\test.png",
            "--transition", "wave",
            "--origin", "cursor",
            "--duration", "850"
        ]);

        Assert.NotNull(cmd);
        Assert.Equal("set", cmd!.Action);
        Assert.Equal(@"C:\test.png", cmd.Path);
        Assert.Equal(TransitionType.Wave, cmd.Transition);
        Assert.Equal(TransitionOrigin.Cursor, cmd.Origin);
        Assert.Equal(850, cmd.DurationMs);
    }

    [Fact]
    public void ParseArgs_InvalidOrEmpty_ReturnsNull()
    {
        Assert.Null(IpcService.ParseArgs([]));
        Assert.Null(IpcService.ParseArgs(["unknown"]));
        Assert.Null(IpcService.ParseArgs(["set"]));
    }
}
