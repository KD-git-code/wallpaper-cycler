using WallpaperCycle.Services;
using Xunit;

namespace WallpaperCycle.Tests;

public sealed class UpdateCheckerTests
{
    [Fact]
    public void IsNewerVersion_ComparesSemVerCorrectly()
    {
        var current = new Version(1, 0, 0);

        Assert.True(UpdateChecker.IsNewerVersion("v1.1.0", current, out var parsedNewer));
        Assert.Equal(new Version(1, 1, 0), parsedNewer);

        Assert.False(UpdateChecker.IsNewerVersion("v1.0.0", current, out var parsedSame));
        Assert.Equal(new Version(1, 0, 0), parsedSame);

        Assert.False(UpdateChecker.IsNewerVersion("v0.9.5", current, out var parsedOlder));
        Assert.Equal(new Version(0, 9, 5), parsedOlder);

        Assert.False(UpdateChecker.IsNewerVersion("invalid", current, out var parsedInvalid));
        Assert.Null(parsedInvalid);
    }
}
