using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainHandTests
{
    // 2026-12-20. Each frame keeps the full 12 px backdrop and 4 px hazard
    // sampling grids. Progress is from the original capture log.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"mountain-hand-{name}", new Rect(135, 124, 1114, 481));

    [Theory]
    [InlineData("early", 405)]    // 152 12:01:32.050
    [InlineData("approach", 413)] // 152 12:22:01.050
    [InlineData("shift", 414)]    // 152 12:22:01.550, camera moves down
    [InlineData("far", 412)]      // 185 12:22:02.562, smoke near the right edge
    [InlineData("near", 413)]     // 185 12:22:03.062
    public void AHandOnTheWideMountainFloorIsVisibleBeforeContact(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceMountainHand.HasGroundHand(frame, progress));
    }

    [Theory]
    [InlineData("portal")] // 152 12:01:34.050, floating platforms and rings
    [InlineData("blade")]  // 152 12:21:35.550, solitary white-edged spike
    [InlineData("sea")]    // 185 12:04:11.062, white runner against a blue sea
    [InlineData("bamboo")] // 185 12:31:47.727
    public void OtherSilhouettesStayExcludedEvenAtTheSameProgress(string name)
    {
        using var frame = Read(name);
        Assert.False(RaceMountainHand.HasGroundHand(frame, 412));
    }

    [Fact]
    public void AWhiteShaftWithoutItsBlackBaseIsNotEnough()
    {
        using var frame = Read("approach");
        using var baseArea = frame.SubMat(new Rect(730, 473, 174, 39));
        baseArea.SetTo(new Scalar(48, 133, 160, 255));
        Assert.False(RaceMountainHand.HasGroundHand(frame, 413));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(399)]
    [InlineData(418)]
    [InlineData(428)]
    public void UnknownOrUnrelatedProgressCannotChangeTheMovement(int progress)
    {
        using var frame = Read("approach");
        Assert.False(RaceMountainHand.HasGroundHand(frame, progress));
    }
}
