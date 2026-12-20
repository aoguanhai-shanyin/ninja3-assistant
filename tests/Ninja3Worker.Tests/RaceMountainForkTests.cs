using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainForkTests
{
    // 2026-12-20. Both strips preserve the entire 12 px sample grid.
    // Each coordinate below is the original progress from the capture log.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"mountain-fork-{name}",
            new Rect(135, 124, 240, 216), new Rect(675, 124, 420, 216));

    [Theory]
    [InlineData("cliff", 631)]    // 152 12:37:47.216, high floor
    [InlineData("early", 632)]    // 152 12:23:23.716, runner already diving
    [InlineData("ring", 633)]     // 152 12:02:56.050, ring visible
    [InlineData("high", 633)]     // 185 12:23:19.727, above the low portal
    [InlineData("platform", 634)] // 152 12:37:48.216, about to leave the ledge
    [InlineData("blade", 635)]    // 185 12:23:20.228, first pendulum
    public void TheMountainCliffIsVisibleBeforeTheLowPortal(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceMountainFork.NeedsJumpOnly(frame, progress));
    }

    [Theory]
    [InlineData("sea", 630)]    // 152 12:46:39.215
    [InlineData("palms", 635)]  // 185 12:05:49.247
    [InlineData("spike", 631)]  // 152 12:28:13.715
    [InlineData("bamboo", 635)] // 152 12:11:35.050
    public void OtherCoursesKeepTheirOwnRoute(string name, int progress)
    {
        using var frame = Read(name);
        Assert.False(RaceMountainFork.NeedsJumpOnly(frame, progress));
    }

    [Theory]
    [InlineData(135, 240)]
    [InlineData(675, 420)]
    public void EitherMissingSideRulesOutTheFork(int x, int width)
    {
        using var frame = Read("early");
        using var occluded = frame.SubMat(new Rect(x, 124, width, 216));
        occluded.SetTo(new Scalar(8, 8, 8, 255));
        Assert.False(RaceMountainFork.NeedsJumpOnly(frame, 632));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(629, false)]
    [InlineData(630, true)]
    [InlineData(635, true)]
    [InlineData(636, false)]
    [InlineData(667, false)]
    public void AMatchingSkyCannotExtendTheFixedWindow(int progress, bool expected)
    {
        using var frame = Read("cliff");
        Assert.Equal(expected, RaceMountainFork.NeedsJumpOnly(frame, progress));
    }
}
