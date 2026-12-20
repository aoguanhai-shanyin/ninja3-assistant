using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainRopeTests
{
    // 2026-12-20. The same mask keeps the background grid and every possible
    // rope and clearance sample. Progress uses the independent live readings.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"mountain-rope-{name}", new Rect(135, 124, 962, 469));

    [Theory]
    [InlineData("start", 539)]      // 152 12:02:25.550
    [InlineData("before-hit", 556)] // 152 12:02:32.550
    [InlineData("first", 541)]      // 152 12:22:51.215
    [InlineData("bird", 551)]       // 185 12:22:50.727
    [InlineData("last", 563)]       // 152 12:23:03.716
    public void AContinuousRopeLetsTheRunnerPassUnderTheBirds(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceMountainRope.HasLowerLane(frame, progress));
    }

    [Theory]
    [InlineData("wide", 543)]
    [InlineData("approach", 539)]   // 152 12:22:50.716, still on thick ground
    [InlineData("hidden", 547)]     // 152 12:22:54.215, rope below the camera
    [InlineData("gap", 659)]        // 152 12:03:07.050, separated rock pillars
    [InlineData("transition", 572)] // 185 12:22:59.727, approaching a board
    [InlineData("board", 572)]      // 152 12:23:08.715, already riding
    public void BrokenOrHiddenSupportAndTheBoardAreNeverAContinuousRope(string name, int progress)
    {
        using var frame = Read(name);
        Assert.False(RaceMountainRope.HasLowerLane(frame, progress));
        Assert.False(RaceMountainRope.HasLowerLane(frame, 550));
        Assert.False(RaceMountainRope.HasLowerLane(frame, 550, following: true));
    }

    [Theory]
    [InlineData("behind", 542)]
    [InlineData("runner", 544)]
    [InlineData("edge", 545)]
    [InlineData("boots", 549)]
    [InlineData("wing", 556)]
    [InlineData("tail", 542)]
    public void AConfirmedRopeStaysLowAsTheRunnerMovesAcrossIt(string name, int progress)
    {
        using var frame = Read(name);
        Assert.False(RaceMountainRope.HasLowerLane(frame, progress));
        Assert.True(RaceMountainRope.HasLowerLane(frame, progress, following: true));
        // Even a brief interruption ahead must return control to gap avoidance.
        using var gap = frame.SubMat(new Rect(608, 388, 40, 206));
        gap.SetTo(new Scalar(42, 152, 210, 255));
        Assert.False(RaceMountainRope.HasLowerLane(frame, progress, following: true));
    }

    [Theory]
    [InlineData(464)]
    [InlineData(488)]
    [InlineData(608)]
    public void TheWingAllowanceCannotHideAGapAhead(int x)
    {
        using var frame = Read("before-hit");
        using var gap = frame.SubMat(new Rect(x, 388, 32, 206));
        gap.SetTo(new Scalar(42, 152, 210, 255));
        Assert.False(RaceMountainRope.HasLowerLane(frame, 556, following: true));
    }

    [Fact]
    public void AShortGapCancelsTheSlideEvenWithMostOfTheRopeStillVisible()
    {
        using var frame = Read("before-hit");
        Assert.True(RaceMountainRope.HasLowerLane(frame, 556));
        using var gap = frame.SubMat(new Rect(608, 452, 40, 84));
        gap.SetTo(new Scalar(42, 152, 210, 255));
        Assert.False(RaceMountainRope.HasLowerLane(frame, 556));
    }

    [Fact]
    public void AThickDarkLedgeDoesNotCountAsAThinRope()
    {
        using var frame = Read("bird");
        using var ledge = frame.SubMat(new Rect(312, 452, 785, 92));
        ledge.SetTo(new Scalar(10, 10, 10, 255));
        Assert.False(RaceMountainRope.HasLowerLane(frame, 551));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(538)]
    [InlineData(565)]
    [InlineData(572)]
    [InlineData(698)]
    public void AVisibleRopeStopsCountingAtTheStartOfTheBoardSection(int progress)
    {
        using var frame = Read("cutoff"); // 152 12:23:04.715, x565
        Assert.True(RaceMountainRope.HasLowerLane(frame, 564));
        Assert.False(RaceMountainRope.HasLowerLane(frame, progress));
        Assert.False(RaceMountainRope.HasLowerLane(frame, progress, following: true));
    }
}
