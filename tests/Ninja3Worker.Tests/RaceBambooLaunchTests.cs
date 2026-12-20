using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceBambooLaunchTests
{
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"bamboo-launch-{name}", new Rect(0, 68, 1252, 652));

    private static long At(int ms) => Qpc.Milliseconds(1000 + ms);

    [Theory]
    [InlineData("ledge", 388)]
    [InlineData("ice", 388)]
    [InlineData("flash", 388)]
    [InlineData("blocked", 390)]
    public void TheFirstFloatingShelfCancelsTheDive(string name, int progress)
    {
        using var frame = Read(name);
        var launch = new RaceBambooLaunch();
        Assert.Equal(BambooLaunch.Climb, launch.Read(frame, progress, At(0), true));
        Assert.Equal(BambooLaunch.None, launch.Read(frame, 0, At(10), true));
        Assert.Equal(BambooLaunch.None, launch.Read(frame, progress, At(20), false));
        Assert.Equal(BambooLaunch.None, launch.Read(frame, 393, At(30), true));
    }

    [Fact]
    public void NeitherTheCliffNorAShelfWithoutRockIsEnough()
    {
        using var frame = Read("ledge");
        var launch = new RaceBambooLaunch();
        using var cliff = frame.SubMat(new Rect(0, 454, 764, 170));
        cliff.SetTo(new Scalar(90, 176, 116, 255));
        Assert.Equal(BambooLaunch.None, launch.Read(frame, 388, At(0), true));
        using var early = Read("initial");
        Assert.Equal(BambooLaunch.None, launch.Read(early, 384, At(10), true));
    }

    [Fact]
    public void WeaponFlashCanPreserveTheConfirmedJumpButCannotStartOne()
    {
        using var shelf = Read("ice");
        using var flight = Read("climbing");
        var launch = new RaceBambooLaunch();
        Assert.Equal(BambooLaunch.None, launch.Read(flight, 389, At(0), true));
        Assert.Equal(BambooLaunch.Climb, launch.Read(shelf, 388, At(10), true));
        Assert.Equal(BambooLaunch.Climb, launch.Read(flight, 389, At(346), true));
        Assert.Equal(BambooLaunch.None, launch.Read(flight, 389, At(1060), true));
        Assert.Equal(BambooLaunch.None, launch.Read(shelf, 388, At(1050), true));
    }

    [Fact]
    public void DiagonalLauncherReleasesBothMovementButtonsOnlyWhileAirborne()
    {
        using var ring = Read("slope");
        using var spent = Read("spent");
        var launch = new RaceBambooLaunch();
        Assert.Equal(BambooLaunch.Coast, launch.Read(ring, 394, At(0), true));
        Assert.Equal(BambooLaunch.None, launch.Read(spent, 395, At(499), true));
        Assert.Equal(BambooLaunch.None, launch.Read(ring, 0, At(520), true));
        ring.Set(604, 190, new Vec4b(0, 0, 0, 255));
        Assert.Equal(BambooLaunch.None, launch.Read(ring, 394, At(540), true));
    }

    [Theory]
    [InlineData("level")]
    [InlineData("rope")]
    [InlineData("spent")]
    public void StraightSpringAndLowerRopeCannotLaunchANewAscent(string name)
    {
        using var frame = Read(name);
        var launch = new RaceBambooLaunch();
        Assert.Equal(BambooLaunch.None, launch.Read(frame, 388, At(0), true));
        Assert.Equal(BambooLaunch.None, launch.Read(frame, 394, At(50), true));
    }

    [Fact]
    public void DoNotPullAHighRunnerOntoTheRopeVisibleBelow()
    {
        using var shelf = Read("flash");
        using var high = Read("high");
        using var above = Read("above");
        var launch = new RaceBambooLaunch();
        Assert.True(RaceBambooLane.HasLowerLane(high, 394));
        Assert.True(RaceBambooLane.HasLowerLane(above, 395));
        Assert.Null(RaceAvoidance.FindRaceHealthBar(high));
        Assert.True(RaceAvoidance.FindRaceHealthBar(high, includeUpper: true) is { Y: < 100 });
        Assert.Equal(BambooLaunch.None, launch.Read(high, 394, At(0), true));
        Assert.Equal(BambooLaunch.Climb, launch.Read(shelf, 388, At(100), true));
        Assert.Equal(BambooLaunch.Coast, launch.Read(high, 394, At(1766), true));
        Assert.Equal(BambooLaunch.Coast, launch.Read(above, 395, At(2100), true));
        Assert.Equal(BambooLaunch.None, launch.Read(above, 395, At(2166), true));
        launch.Reset();
        Assert.Equal(BambooLaunch.None, launch.Read(high, 394, At(2200), true));
    }

    [Fact]
    public void RestoreTheLowerRouteWhenTheRunnerLandsOnTheRope()
    {
        using var shelf = Read("blocked");
        using var rope = Read("rope");
        var launch = new RaceBambooLaunch();
        Assert.True(RaceBambooLane.HasLowerLane(rope, 393));
        Assert.Equal(BambooLaunch.Climb, launch.Read(shelf, 390, At(0), true));
        Assert.Equal(BambooLaunch.None, launch.Read(rope, 393, At(1500), true));
    }
}
