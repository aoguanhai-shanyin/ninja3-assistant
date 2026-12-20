using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainSpikeTests
{
    // 152, 2026-12-20. Keep the complete sky grid and every candidate
    // column on all four spike scans, including the space below the base.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"mountain-spikes-{name}", new Rect(135, 124, 1113, 484));

    [Theory]
    [InlineData("first", 327)] // 12:35:56.215
    [InlineData("far", 331)]   // 12:35:57.216, second visible spike at x1233
    [InlineData("slope", 335)] // 12:49:12.215
    [InlineData("third", 341)] // 12:49:14.716
    [InlineData("close", 341)] // 12:49:15.216, before impact and slow
    public void EachGroupOnTheOpeningSlopeCanCancelADive(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceSpikeRows.HasMountainSpikes(frame, progress));
    }

    [Theory]
    [InlineData("dark", 331)]   // 12:49:09.715, vision obscured
    [InlineData("single", 325)] // 12:53:23.215, only one spike in view
    [InlineData("ledge", 342)]  // 12:53:28.215, dark edges 167 px apart
    [InlineData("sea", 332)]    // 12:44:48.716
    public void DarknessASingleTipOrTheNextLedgeDoNotCount(string name, int progress)
    {
        using var frame = Read(name);
        Assert.False(RaceSpikeRows.HasMountainSpikes(frame, progress));
    }

    [Fact]
    public void UsingTheWiderBambooPitchWouldConfuseTheTwoEdgesOfTheCliff()
    {
        using var frame = Read("ledge");
        var rows = frame.AsRows<Vec4b>();
        Assert.True(RaceSpikeRows.HasPair(rows, 548, gapOffset: 59, end: 1248, minPitch: 146, maxPitch: 199));
        Assert.False(RaceSpikeRows.HasMountainSpikes(frame, 342));
    }

    [Fact]
    public void DarkColumnsContinuingBelowTheBaseAreRejected()
    {
        using var frame = Read("slope");
        for (int foot = 500; foot <= 548; foot += 16)
        {
            using var below = frame.SubMat(new Rect(272, foot + 59, 976, 1));
            below.SetTo(new Scalar(0, 0, 0, 255));
        }
        Assert.False(RaceSpikeRows.HasMountainSpikes(frame, 335));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(324)]
    [InlineData(344)]
    [InlineData(578)]
    public void TheOpeningRowsCannotTakeOverOtherSections(int progress)
    {
        using var frame = Read("slope");
        Assert.False(RaceSpikeRows.HasMountainSpikes(frame, progress));
    }
}
