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
