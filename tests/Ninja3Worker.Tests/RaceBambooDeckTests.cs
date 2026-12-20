using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceBambooDeckTests
{
    // 152, 2026-12-20. All cases preserve the same 12 px background grid
    // and the five full 8 px sampling rows. Progress comes from the live log.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"bamboo-deck-{name}", new Rect(135, 124, 955, 417));

    [Theory]
    [InlineData("first", 573)]  // 12:06:58.050, first platform over the rope
    [InlineData("second", 587)] // 12:07:04.550, after a ground-level cloud
    [InlineData("smoke", 597)]  // 12:07:13.050, rope partly hidden
    public void AVisiblePlatformAheadAllowsJumpingOverTheRope(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceBambooDeck.HasUpperDeck(frame, progress));
    }

    [Fact]
    public void DoNotStartOnTheBareRopeOrKeepJumpingAfterLandingAbove()
    {
        using var bare = Read("bare");         // 12:11:16.050
        using var approach = Read("approach"); // 12:11:16.550
        using var edge = Read("edge");         // 12:11:17.550
        using var landed = Read("landed");     // 12:11:18.050
        Assert.False(RaceBambooDeck.HasUpperDeck(bare, 585));
        Assert.True(RaceBambooDeck.HasUpperDeck(approach, 586));
        Assert.True(RaceBambooDeck.HasUpperDeck(edge, 589));
        Assert.False(RaceBambooDeck.HasUpperDeck(landed, 589));
    }

    [Theory]
    [InlineData("needles", 596)] // 12:07:12.050, only alternating spikes
    [InlineData("spent", 598)]   // 12:07:14.550, platform already behind
    public void SpikesAloneOrTheTrailingEdgeAreNotAnEntrance(string name, int progress)
    {
        using var frame = Read(name);
        Assert.False(RaceBambooDeck.HasUpperDeck(frame, progress));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(423)]
    [InlineData(570)]
    [InlineData(601)]
    [InlineData(705)]
    public void TheEarlierLowerLaneAndTheSpringsKeepTheirOwnActions(int progress)
    {
        using var frame = Read("second");
        Assert.False(RaceBambooDeck.HasUpperDeck(frame, progress));
    }

    [Fact]
    public void AThickFloorOrAnotherMapCannotUseTheSameBeam()
    {
        using var frame = Read("first");
        using var floor = frame.SubMat(new Rect(280, 490, 801, 51));
        floor.SetTo(new Scalar(0, 0, 0, 255));
        Assert.False(RaceBambooDeck.HasUpperDeck(frame, 573));

        using var cave = Read("first");
        using var background = cave.SubMat(new Rect(135, 220, 955, 205));
        background.SetTo(new Scalar(128, 100, 67, 255));
        Assert.False(RaceBambooDeck.HasUpperDeck(cave, 573));
    }
}
