using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceBambooKiteTests
{
    // The same sparse mask preserves each background, runway, sail and ledge probe.
    // The blue pointer was read separately, outside the terrain sample.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"bamboo-kite-{name}", new Rect(135, 124, 1094, 541));

    [Theory]
    [InlineData("dash", 667)] // 152, the dash began before the kite entered the screen.
    [InlineData("item", 669)] // 185, the last red item before the same dash.
    [InlineData("fast", 661)] // The red pickup arrives at the right edge before x667.
    [InlineData("late", 666)]
    public void OnlySkillsWaitForTheKiteOnTheLastRowOfFish(string name, int progress)
    {
        using var frame = Read(name);
        Assert.Equal(BambooKite.ReserveSkills, new RaceBambooKite().Read(frame, progress, Qpc.Now, true));
        Assert.Equal(BambooKite.None, new RaceBambooKite().Read(frame, 659, Qpc.Now, true));
        Assert.Equal(BambooKite.None, new RaceBambooKite().Read(frame, 672, Qpc.Now, true));
        foreach (var area in new[] { new Rect(328, 430, 812, 24), new Rect(480, 480, 660, 1),
                     new Rect(480, 512, 660, 1) })
        {
            using var copy = frame.Clone();
            using var missing = copy.SubMat(area);
            missing.SetTo(Scalar.Black);
            Assert.Equal(BambooKite.None, new RaceBambooKite().Read(copy, progress, Qpc.Now, true));
        }
    }

    [Theory]
    [InlineData("early", 663, 1008, 360)]
    [InlineData("high", 672, 1144, 416)]
    [InlineData("low", 672, 972, 356)]
    [InlineData("near", 672, 704, 348)]
    public void OnlyTheCrossedPaperKiteBesideTheLedgeStopsMovement(
        string name, int progress, int x, int y)
    {
        using var frame = Read(name);
        Assert.Equal(BambooKite.Walk, new RaceBambooKite().Read(frame, progress, Qpc.Now, true));
        foreach (var area in new[] { new Rect(x - 49, y - 40, 99, 81), new Rect(x - 191, y + 159, 23, 23) })
        {
            using var copy = frame.Clone();
            using var missing = copy.SubMat(area);
            missing.SetTo(Scalar.Black);
            Assert.Equal(BambooKite.None, new RaceBambooKite().Read(copy, progress, Qpc.Now, true));
        }
        using var background = frame.SubMat(new Rect(135, 124, 955, 301));
        background.SetTo(new Scalar(55, 102, 170, 255));
        Assert.Equal(BambooKite.None, new RaceBambooKite().Read(frame, progress, Qpc.Now, true));
    }

    [Theory]
    [InlineData("charged", 671)]
    [InlineData("flat", 667)]
    [InlineData("riding", 672)]
    [InlineData("near", 0)]
    [InlineData("near", 659)]
    [InlineData("near", 675)]
    [InlineData("near", 693)]
    public void NoHoldOnABarePlatformMountedKiteOrSpring(string name, int progress)
    {
        using var frame = Read(name);
        Assert.Equal(BambooKite.None, new RaceBambooKite().Read(frame, progress, Qpc.Now, true));
    }

    [Fact]
    public void TheLastFishPassesBeforeTheKiteAppearsSoStopTheNextJumpOnTheClearDeck()
    {
        using var item = Read("item");
        using var charged = Read("charged");
        using var kite = Read("high");
        long at = Qpc.Now;
        var gate = new RaceBambooKite();
        BambooKite At(Mat frame, int x, int ms) => gate.Read(frame, x, at + Qpc.Milliseconds(ms), true);
        Assert.Equal(BambooKite.ReserveSkills, At(item, 669, 0));
        Assert.Equal(BambooKite.Walk, At(charged, 671, 1000));
        Assert.Equal(BambooKite.Walk, At(charged, 671, 1300));
        Assert.Equal(BambooKite.Walk, At(kite, 672, 1676));
        Assert.Equal(BambooKite.Walk, At(kite, 672, 2176));
        Assert.Equal(BambooKite.None, At(kite, 672, 2726));
        Assert.Equal(BambooKite.None, At(kite, 672, 2176));
        Assert.Equal(BambooKite.None, At(kite, 672, 3000));
        gate.Reset();
        Assert.Equal(BambooKite.ReserveSkills, At(item, 669, 0));
        Assert.Equal(BambooKite.ReserveSkills, At(item, 669, 2000));
        Assert.Equal(BambooKite.None, At(item, 669, 2600));
        Assert.Equal(BambooKite.None, At(item, 669, 3500));
    }

    [Theory]
    [InlineData("flat")] // fish still extend to the right
    [InlineData("riding")] // open air, no ledge
    public void TheApproachNeverStopsJumpingOverMissingTerrainOrAFullRowOfFish(string name)
    {
        using var item = Read("fast");
        using var other = Read(name);
        using var charged = Read("charged");
        var gate = new RaceBambooKite();
        long at = Qpc.Now;
        Assert.Equal(BambooKite.ReserveSkills, gate.Read(item, 661, at, true));
        Assert.Equal(BambooKite.ReserveSkills, gate.Read(other, 662, at + Qpc.Milliseconds(350), true));
        Assert.Equal(BambooKite.Walk, gate.Read(charged, 663, at + Qpc.Milliseconds(650), true));
        Assert.Equal(BambooKite.None, gate.Read(charged, 664, at + Qpc.Milliseconds(2600), true));
        Assert.Equal(BambooKite.None, gate.Read(charged, 663, at + Qpc.Milliseconds(700), true));
        gate.Reset();
        Assert.Equal(BambooKite.None, gate.Read(charged, 663, at, true));
    }

    [Fact]
    public void HiddenOrMissingControlsReleaseTheKiteAndCannotRenewAnOldHold()
    {
        using var frame = Read("near");
        var gate = new RaceBambooKite();
        long at = Qpc.Now;
        Assert.Equal(BambooKite.Walk, gate.Read(frame, 672, at, true));
        Assert.Equal(BambooKite.None, gate.Read(frame, 672, at + Qpc.Milliseconds(25), false));
        Assert.Equal(BambooKite.None, gate.Read(frame, 672, at + Qpc.Milliseconds(30), true));
        gate.Reset();
        Assert.Equal(BambooKite.Walk, gate.Read(frame, 672, at, true));
        Assert.Equal(BambooKite.None, gate.Read(frame, 0, at + Qpc.Milliseconds(25), true));
        Assert.Equal(BambooKite.None, gate.Read(frame, 672, at + Qpc.Milliseconds(30), true));
    }
}
