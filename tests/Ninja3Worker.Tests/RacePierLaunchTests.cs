using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RacePierLaunchTests
{
    // Five sampled sky rows, the entire pole scan, the pier and the water
    // underneath. All samples on each grid come from the same frame.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"sea-upper-{name}",
            new Rect(546, 0, 459, 57), new Rect(264, 382, 943, 178));

    [Theory]
    [InlineData("ice-a", 466)] // 185 12:45:07.233
    [InlineData("ice-b", 467)] // 185 12:49:07.226
    [InlineData("ice-c", 467)] // 185 13:13:14.607
    [InlineData("under", 469)]
    [InlineData("mid", 470)]
    [InlineData("hud", 470)]
    [InlineData("ahead", 470)]
    public void TheHighRingIsVisibleEvenWhenNoSpikesRemain(string name, int progress)
    {
        using var frame = Read(name);
        Assert.Equal(0, RaceSeaObstacles.PierEdge(frame, progress, true, out bool jump));
        Assert.False(jump);
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, progress));
        Assert.True(RaceSeaObstacles.HasPierLaunch(frame, progress));
        Assert.False(RaceSeaObstacles.HasPierLaunch(frame, 0));
        Assert.False(RaceSeaObstacles.HasPierLaunch(frame, 462));
        Assert.False(RaceSeaObstacles.HasPierLaunch(frame, 472));
    }

    [Theory]
    [InlineData("passed")]
    [InlineData("wake")]
    [InlineData("behind")]
    [InlineData("posts")]
    [InlineData("gaps")]
    [InlineData("ice")]
    [InlineData("pier")]
    [InlineData("rope")]
    public void TheHudTheNextSpikesOrAWeaponFlashAreNotAnUpperRing(string name)
    {
        using var image = Read(name);
        Assert.False(RaceSeaObstacles.HasPierLaunch(image, 467));
    }

    [Fact]
    public void OnlyTheUnprotectedGapAfterTheIceAttackNeedsJumpOnly()
    {
        using var ice = Read("ice");
        using var upper = Read("ice-c");
        using var next = Read("wake");
        var route = new RacePierApproach();
        long start = Qpc.Now;
        Assert.False(route.Read(ice, 464, start, true, true));
        Assert.False(route.Read(upper, 467, start + Qpc.Milliseconds(997), true, true));
        Assert.True(RaceSeaObstacles.HasPierLaunch(upper, 467));
        Assert.True(route.Read(next, 467, start + Qpc.Milliseconds(1331), true, true));
        Assert.False(route.WantsJump);
        Assert.False(RaceSeaObstacles.HasPierLaunch(next, 467));
    }

    [Fact]
    public void TheDetectionRequiresBothSlopingEdgesAndTheActualLowerDeck()
    {
        using var image = Read("ice-b");
        using var clear = Read("gaps");
        using var rows = Read("posts");
        using var rope = Read("rope");
        var horizon = new Rect(546, 0, 459, 57);
        using var ring = image.SubMat(horizon);
        foreach (var target in new[] { clear, rows, rope })
        {
            using var cut = target.SubMat(horizon);
            ring.CopyTo(cut);
        }
        Assert.True(RaceSeaObstacles.HasPierLaunch(clear, 467));
        Assert.False(RaceSeaObstacles.HasPierLaunch(rows, 467));
        Assert.False(RaceSeaObstacles.HasPierLaunch(rope, 467));
        using var upper = image.SubMat(new Rect(546, 0, 459, 5));
        using var lower = clear.SubMat(new Rect(546, 48, 459, 9));
        upper.SetTo(new Scalar(150, 190, 240, 255));
        lower.SetTo(new Scalar(150, 190, 240, 255));
        Assert.False(RaceSeaObstacles.HasPierLaunch(image, 467));
        Assert.False(RaceSeaObstacles.HasPierLaunch(clear, 467));
    }
}
