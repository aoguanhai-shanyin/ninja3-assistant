using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaPierTrapsTests
{
    // 2026-12-20. The same grid preserves every candidate skull location,
    // the complete pier and water scans, and the forward spike check.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"sea-pier-traps-{name}", new Rect(324, 338, 888, 215));

    [Theory]
    [InlineData("first", 439)] // 152 12:31:36.216
    [InlineData("pair", 447)]  // 152 12:31:39.215
    [InlineData("far", 439)]   // 185 12:44:56.729
    [InlineData("board", 437)] // 185 12:48:55.226, loose board behind the runner
    [InlineData("last", 450)]  // 152 13:03:41.215
    public void AChargeHangingOverThePierStartsTheLowRoute(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceSeaPierTraps.HasLowerLane(frame, progress));
    }

    [Fact]
    public void APassingPalmCanHideTheChargeButCannotStartTheRoute()
    {
        using var before = Read("wake"); // 152 13:03:38.216
        using var palm = Read("palm");   // 152 13:03:38.715
        bool following = RaceSeaPierTraps.HasLowerLane(before, 440);
        Assert.True(following);
        Assert.False(RaceSeaPierTraps.HasLowerLane(palm, 440));
        Assert.True(RaceSeaPierTraps.HasLowerLane(palm, 440, following));
    }

    [Theory]
    [InlineData("high", 451)]   // 152 12:27:05.715, alternate route
    [InlineData("flash", 443)]  // 185 12:04:31.071, planks obscured
    [InlineData("single", 451)] // 185 12:04:34.061, first spike at the right edge
    [InlineData("row", 451)]    // 152 12:31:43.215, replay x455 with a stale pointer
    public void TheCurrentSurfaceMustStillBeSafeEvenWhileFollowing(string name, int progress)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaPierTraps.HasLowerLane(frame, progress));
        Assert.False(RaceSeaPierTraps.HasLowerLane(frame, progress, following: true));
    }

    [Theory]
    [InlineData(372)]
    [InlineData(720)]
    public void AGapUnderOrAheadOfTheRunnerEndsTheSlide(int x)
    {
        using var frame = Read("pair");
        using var gap = frame.SubMat(new Rect(x, 492, 36, 32));
        gap.SetTo(new Scalar(12, 165, 210, 255));
        Assert.False(RaceSeaPierTraps.HasLowerLane(frame, 447, following: true));
    }

    [Fact]
    public void AWhiteFaceWithoutTheRedChargeIsNotEnough()
    {
        using var frame = Read("pair");
        using var charge = frame.SubMat(new Rect(670, 388, 92, 32));
        charge.SetTo(new Scalar(12, 165, 210, 255));
        Assert.False(RaceSeaPierTraps.HasLowerLane(frame, 447));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(436)]
    [InlineData(452)]
    [InlineData(489)]
    public void APreviousSightingCannotCarryTheSlideOutsideTheFirstPier(int progress)
    {
        using var frame = Read("first");
        Assert.False(RaceSeaPierTraps.HasLowerLane(frame, progress, following: true));
    }
}
