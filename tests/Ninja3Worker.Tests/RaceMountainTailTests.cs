using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainTailTests
{
    // The 19 x 44 grid contains only synthetic lip, rock and empty samples.
    // Progress is measured separately, before JPEG encoding.
    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceTerrain", $"mountain-tail-{name}", new Rect(0, 0, 19, 44));
        var rows = frame.AsRows<Vec4b>();
        for (int y = 0; y < 44; y++)
        for (int x = 0; x < 19; x++)
            rows[364 + 8 * y][556 + 16 * x] = rows[y][x];
        return frame;
    }

    private static RaceMountainGap Approach()
    {
        // Clear sky at x671 identifies the approach, before lightning covers it.
        using var sky = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(9, 80, 127, 255));
        var gap = new RaceMountainGap();
        Assert.True(gap.Read(sky, 671, At(0)));
        return gap;
    }

    private static long At(int ms) => Qpc.Milliseconds(1000 + ms);

    [Theory]
    [InlineData("turn", 673, 333)]    // 185 17:07:03.711
    [InlineData("edge", 674, 667)]    // 185 17:07:04.045
    [InlineData("flash", 676, 1001)]  // 185 17:07:04.379
    [InlineData("fall", 674, 1000)]   // 152 12:23:45.215
    public void KeepJumpingOverTheSecondBreakDuringLightning(string name, int x, int delay)
    {
        using var frame = Read(name);
        Assert.True(Approach().Read(frame, x, At(delay)));
    }

    [Theory]
    [InlineData("axe", 673)]   // 185 13:58:07.938
    [InlineData("deck", 673)]  // 152 12:23:44.715
    [InlineData("after", 677)] // 185 17:07:04.712
    public void SolidBlueFloorKeepsTheUsualMovement(string name, int x)
    {
        using var frame = Read(name);
        Assert.False(Approach().Read(frame, x, At(650)));
    }

    [Fact]
    public void MissingFloorCannotStartOrRenewTheApproach()
    {
        using var frame = Read("edge");
        var gap = new RaceMountainGap();
        Assert.False(gap.Read(frame, 674, At(100)));
        gap = Approach();
        Assert.False(gap.Read(frame, 674, At(0)));
        Assert.False(gap.Read(frame, 0, At(250)));
        Assert.False(gap.Read(frame, 678, At(400)));
        Assert.True(gap.Read(frame, 674, At(1300)));
        Assert.False(gap.Read(frame, 674, At(1501)));
        gap = Approach();
        gap.Reset();
        Assert.False(gap.Read(frame, 674, At(100)));
    }
}
