using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceBambooLaneTests
{
    // 152, 2026-12-20. The same mask retains all possible background, rope,
    // pickup and spike samples in every frame. Progress is a separate input
    // read from the original bar, which the terrain crops exclude.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"bamboo-lane-{name}", new Rect(135, 71, 1030, 646));

    // Progress comes from the blue pointer in the source image. Each crop keeps
    // the same sampled pixels of the map and downhill surface, without players' names.
    private static Mat Opening(string name) =>
        TestFrames.Read("RaceTerrain", $"bamboo-start-{name}",
            new Rect(135, 124, 955, 301), new Rect(704, 512, 136, 172));

    [Theory]
    [InlineData("before", 291)] // 152, before the first row enters
    [InlineData("raised", 292)] // 185, camera shifts up during the approach
    [InlineData("first", 295)]  // 185, first row
    [InlineData("second", 305)] // 152, descending second row
    public void OpeningSlopeSelectsJumpOnlyForBothBombRows(string name, int progress)
    {
        using var frame = Opening(name);
        Assert.True(RaceBambooLane.HasOpeningSlope(frame, progress));
        Assert.False(RaceBambooLane.HasOpeningSlope(frame, 0));
        Assert.False(RaceBambooLane.HasOpeningSlope(frame, 290));
        Assert.False(RaceBambooLane.HasOpeningSlope(frame, 306));
        Assert.False(RaceBambooLane.HasOpeningSlope(frame, 425));
    }

    [Fact]
    public void TheFirstPlatformOrAnotherMapCannotInhibitSliding()
    {
        using var platform = Opening("platform");
        Assert.False(RaceBambooLane.HasOpeningSlope(platform, 295));
        using var frame = Opening("first");
        using var backdrop = frame.SubMat(new Rect(135, 124, 955, 301));
        backdrop.SetTo(new Scalar(40, 108, 170, 255));
        Assert.False(RaceBambooLane.HasOpeningSlope(frame, 295));
    }

    [Theory]
    [InlineData("first-approach", 393)] // First appearance of the lower rope, 152.
    [InlineData("first-edge", 398)]     // The next pickup is behind the HUD, 185.
    [InlineData("first-row", 402)]      // The upper spikes are already close.
    [InlineData("first-drop", 408)]     // Landing on the rope before the second row.
    public void TheEarlierRopeLeadsBelowTheSpikedPlatforms(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceBambooLane.HasLowerLane(frame, progress));
        Assert.False(RaceBambooLane.HasLowerLane(frame, 392, following: true));
        Assert.False(RaceBambooLane.HasLowerLane(frame, 414, following: true));
        Assert.False(RaceBambooLane.HasLowerLane(frame, 415, following: true));
        Assert.False(RaceBambooLane.HasLowerLane(frame, 0, following: true));
        using var gap = frame.SubMat(new Rect(600, 335, 106, 380));
        gap.SetTo(new Scalar(65, 160, 80, 255));
        Assert.False(RaceBambooLane.HasLowerLane(frame, progress, following: true));
    }

    [Fact]
    public void NeitherTheIsolatedPlatformNorTheSingleSpikedRopeCanStartTheEarlyLane()
    {
        using var gap = Read("gap");
        using var single = Read("single");
        Assert.False(RaceBambooLane.HasLowerLane(gap, 400, following: true));
        Assert.False(RaceBambooLane.HasLowerLane(single, 403));
    }

    [Fact]
    public void ARunnerCanCoverTheRopeButNotABreakAhead()
    {
        var forest = new Scalar(70, 160, 90, 255);
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, forest);
        var gold = new Scalar(244, 163, 42, 255);
        Cv2.Rectangle(frame, new Rect(260, 510, 875, 12), new Scalar(12, 12, 12, 255), -1);
        Cv2.Rectangle(frame, new Rect(342, 449, 72, 78), forest, -1);
        Cv2.Rectangle(frame, new Rect(506, 465, 22, 20), gold, -1);
        Cv2.Rectangle(frame, new Rect(678, 465, 22, 20), gold, -1);
        Assert.True(RaceBambooLane.HasLowerLane(frame, 423));
        Cv2.Rectangle(frame, new Rect(496, 455, 220, 40), forest, -1);
        Assert.False(RaceBambooLane.HasLowerLane(frame, 424));
        Assert.True(RaceBambooLane.HasLowerLane(frame, 424, following: true));
        Assert.False(RaceBambooLane.HasLowerLane(frame, 0, following: true));
        Assert.False(RaceBambooLane.HasLowerLane(frame, 439, following: true));
        Cv2.Rectangle(frame, new Rect(642, 440, 72, 124), forest, -1);
        Assert.False(RaceBambooLane.HasLowerLane(frame, 424, following: true));
    }

    [Theory]
    [InlineData(450, 519, 758, true)]   // 152, 12:10:17
    [InlineData(451, 573, 813, true)]   // 185, 12:36:49
    [InlineData(452, 572, 812, true)]   // 185, 12:40:48
    [InlineData(467, 841, 1081, true)]  // second group, 12:40:59
    [InlineData(425, 572, 812, false)]
    [InlineData(0, 572, 812, false)]
    [InlineData(452, 572, 736, false)]
    [InlineData(452, 572, 572, false)]
    public void JumpOverSpikesRootedOnTheSingleRope(int progress, int first, int second, bool expected)
    {
        var forest = new Scalar(70, 160, 90, 255);
        var black = new Scalar(12, 12, 12, 255);
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, forest);
        Cv2.Rectangle(frame, new Rect(260, 510, 1000, 12), black, -1);
        foreach (int x in new[] { first, second })
            Cv2.Rectangle(frame, new Rect(x - 3, 354, 6, 158), black, -1);
        Assert.Equal(expected, RaceBambooLane.HasRopeSpikes(frame, progress));
        Assert.False(RaceBambooLane.HasLowerLane(frame, progress));
        Cv2.Rectangle(frame, new Rect(260, 510, 1000, 12), forest, -1);
        Assert.False(RaceBambooLane.HasRopeSpikes(frame, progress));
        Cv2.Rectangle(frame, new Rect(260, 510, 1000, 12), black, -1);
        Cv2.Rectangle(frame, new Rect(135, 124, 955, 301), new Scalar(44, 120, 179, 255), -1);
        Assert.False(RaceBambooLane.HasRopeSpikes(frame, progress));
    }

    [Theory]
    [InlineData("approach", 418)] // 11:52:45.329, before the upper spikes are visible
    [InlineData("split", 425)]    // 11:52:46.329
    [InlineData("upper", 423)]    // 11:52:46.829
    public void AContinuousLowerRouteAppearsBeforeTheUpperSpikes(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceBambooLane.HasLowerLane(frame, progress));
    }

    [Theory]
    [InlineData("gap")]    // 11:52:44.829
    [InlineData("single")] // 11:53:05.329, spikes rooted on the only rope
    public void AGapOrSpikesOnTheRopeDoNotAllowRunningBelow(string name)
    {
        using var frame = Read(name);
        Assert.False(RaceBambooLane.HasLowerLane(frame, 423));
    }

    [Fact]
    public void UpperSpikesCanConfirmTheLaneWhenPickupsAreCoveredButNeverBridgeAGap()
    {
        using var frame = Read("upper");
        var bamboo = new Scalar(70, 160, 90, 255);
        using var pickups = frame.SubMat(new Rect(350, 438, 800, 62));
        pickups.SetTo(bamboo);
        Assert.True(RaceBambooLane.HasLowerLane(frame, 423));

        using var gap = frame.SubMat(new Rect(660, 440, 83, 170));
        gap.SetTo(bamboo);
        Assert.False(RaceBambooLane.HasLowerLane(frame, 423));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(415)]
    [InlineData(439)]
    [InlineData(705)]
    public void TheForkRequiresCurrentProgressInItsOwnSection(int progress)
    {
        using var frame = Read("split");
        Assert.False(RaceBambooLane.HasLowerLane(frame, progress));
    }

    [Fact]
    public void RopeAndOnePickupDoNotSufficeAndOtherMapsStayExcluded()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(70, 160, 90, 255));
        var orange = new Scalar(244, 163, 42, 255);
        Cv2.Rectangle(frame, new Rect(260, 510, 870, 12), new Scalar(12, 12, 12, 255), -1);
        Cv2.Rectangle(frame, new Rect(506, 465, 22, 20), orange, -1);
        Assert.False(RaceBambooLane.HasLowerLane(frame, 423));
        Cv2.Rectangle(frame, new Rect(678, 465, 22, 20), orange, -1);
        Assert.True(RaceBambooLane.HasLowerLane(frame, 423));

        using var cave = frame.SubMat(new Rect(135, 124, 955, 301));
        cave.SetTo(new Scalar(128, 100, 67, 255));
        Assert.False(RaceBambooLane.HasLowerLane(frame, 423));
    }
}
