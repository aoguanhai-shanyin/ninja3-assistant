using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainLaunchTests
{
    // The blue platform, the slanted rim, and the down arrow on the same
    // frame. Only the sampled pixels survive. The progress bar is independent.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"mountain-ring-{name}", new Rect(28, 368, 601, 237),
            new Rect(560, 124, 465, 269), new Rect(174, 604, 33, 51));

    [Theory]
    [InlineData("rise", 735, 900, 280)]
    [InlineData("high", 736, 720, 356)]
    [InlineData("center", 739, 636, 176)]
    [InlineData("before-drop", 740, 848, 208)]
    [InlineData("drop", 741, 664, 256)]
    public void TheSameUpperEntranceIsVisibleWithDifferentCameraHeights(
        string name, int progress, int x, int y)
    {
        using var frame = Read(name);
        var ring = Assert.IsType<ScreenPoint>(RaceMountainLaunch.FirstRing(frame, progress));
        Assert.InRange(ring.X, x - 20, x + 20);
        Assert.InRange(ring.Y, y - 12, y + 12);
        Assert.Null(RaceMountainLaunch.FirstRing(frame, 0));
        Assert.Null(RaceMountainLaunch.FirstRing(frame, 734));
        Assert.Null(RaceMountainLaunch.FirstRing(frame, 742));
        Assert.True(new RaceMountainLaunch().Read(frame, progress, Qpc.Now, true));
    }

    [Theory]
    [InlineData("under", 738)]
    [InlineData("past", 740)]
    [InlineData("next", 741)] // Force the later launcher into the first one's window.
    [InlineData("low-ring", 735)]
    [InlineData("axe", 737)]
    [InlineData("two-lanes", 741)]
    [InlineData("sea", 735)]
    public void OtherPlatformsAndRingsCannotStartProtection(string name, int progress)
    {
        using var frame = Read(name);
        Assert.Null(RaceMountainLaunch.FirstRing(frame, progress));
        Assert.False(new RaceMountainLaunch().Read(frame, progress, Qpc.Now, true));
    }

    [Fact]
    public void OnlyAnAirborneRunnerWithBothLandmarksKeepsTheCurrentJump()
    {
        using var center = Read("center");
        using var rise = Read("rise");
        using var high = Read("high");
        using var edge = rise.SubMat(new Rect(28, 368, 601, 237));
        using var ring = high.SubMat(new Rect(620, 270, 200, 126));
        edge.SetTo(Scalar.Black);
        ring.SetTo(Scalar.Black);
        long now = Qpc.Now;
        var route = new RaceMountainLaunch();
        Assert.False(route.Read(rise, 735, now, true));
        Assert.False(route.Read(high, 736, now + Qpc.Milliseconds(60), true));
        Assert.False(route.Read(center, 739, now + Qpc.Milliseconds(120), false));
        Assert.True(route.Read(center, 739, now + Qpc.Milliseconds(180), true));
        using var arrow = center.SubMat(new Rect(174, 604, 33, 51));
        arrow.SetTo(Scalar.Black);
        Assert.NotNull(RaceMountainLaunch.FirstRing(center, 739));
        Assert.False(route.Read(center, 739, now + Qpc.Milliseconds(200), true));
        Assert.False(new RaceMountainLaunch().Read(center, 739, now, true));
    }

    [Fact]
    public void ProtectionExpiresBeforeTheNextLaunchEvenWithRepeatedFrames()
    {
        using var frame = Read("center");
        using var clear = Read("past");
        var route = new RaceMountainLaunch();
        long now = Qpc.Now;
        bool Keep(Mat image, int progress, int ms) =>
            route.Read(image, progress, now + Qpc.Milliseconds(ms), true);
        Assert.True(Keep(frame, 739, 0));
        Assert.True(Keep(clear, 740, 380));
        Assert.False(Keep(clear, 740, 405));
        Assert.False(Keep(frame, 739, 100));
        route.Reset();
        Assert.True(Keep(frame, 739, 0));
        Assert.True(Keep(frame, 739, 900));
        Assert.False(Keep(frame, 739, 1050));
        Assert.False(Keep(frame, 739, 1300));
        route.Reset();
        Assert.True(Keep(frame, 739, 0));
        Assert.False(Keep(frame, 742, 70));
        Assert.False(Keep(frame, 0, 90));
    }
}
