using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaLateLaneTests
{
    [Theory]
    [InlineData("near", 715)]
    [InlineData("flank", 697)]
    public void ACloseDiverVetoesTheSlideEvenWithAWakeAndHighFish(string name, int pointer)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaLane.HasLowerLane(frame, pointer));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0));

        // Remove only the near fish. The original wake and upper fish still permit the slide.
        Cv2.Rectangle(frame, new Rect(360, 324, 90, 96), new Scalar(10, 174, 217, 255), -1);
        Assert.True(RaceSeaLane.HasLowerLane(frame, pointer));
    }

    [Fact]
    public void ClearWaterCanStartJustAfterThePier()
    {
        using var frame = Read("after-pier");
        Assert.True(RaceSeaLane.HasLowerLane(frame, 688));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 682));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 729));
        Cv2.Rectangle(frame, new Rect(240, 420, 210, 150), new Scalar(10, 174, 217, 255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 688));
    }

    [Fact]
    public void APassedDiverBehindTheRunnerDoesNotForceAnUpwardTurn()
    {
        using var frame = Read("passed");
        Assert.True(RaceSeaLane.HasLowerLane(frame, 698));
    }

    [Theory]
    [InlineData("leaves")]
    [InlineData("leaves-next")]
    public void ABrieflyObscuredSurfaceCanOnlyContinueAClearLateSlide(string name)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 716));
        Assert.True(RaceSeaLane.HasLowerLane(frame, 716, following: true));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 565, following: true));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 721, following: true));

        // Preserve the water sample area but remove the runner's wake.
        Cv2.Rectangle(frame, new Rect(240, 420, 210, 150), new Scalar(10, 174, 217, 255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 716, following: true));
    }

    [Fact]
    public void PassingLeavesNeverExcuseALowFishOrALargeObstruction()
    {
        using var frame = Read("leaves-next");
        using var fish = Read("flank");
        var near = new Rect(390, 396, 66, 84);
        using var from = fish.SubMat(near);
        using var to = frame.SubMat(near);
        from.CopyTo(to);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 716, following: true));

        using var blocked = Read("leaves");
        Cv2.Rectangle(blocked, new Rect(780, 390, 24, 180), Scalar.All(0), -1);
        Assert.False(RaceSeaLane.HasLowerLane(blocked, 716, following: true));
    }

    [Theory]
    [InlineData("diving", 714)]
    [InlineData("platform", 705)]
    [InlineData("deep", 706)]
    public void LowPuffersAreVisibleBeforeTheNextDrop(string name, int pointer)
    {
        using var frame = Read(name);
        Assert.True(RaceSeaLane.HasDivingSchool(frame, pointer));
        Assert.False(RaceSeaLane.HasLowerLane(frame, pointer));
        Assert.False(RaceSeaLane.HasDivingSchool(frame, 0));
        Assert.False(RaceSeaLane.HasDivingSchool(frame, 682));
        Assert.False(RaceSeaLane.HasDivingSchool(frame, 721));
        Cv2.Rectangle(frame, new Rect(558, 390, 540, 165), Scalar.All(0), -1);
        Assert.False(RaceSeaLane.HasDivingSchool(frame, pointer));
    }

    [Theory]
    [InlineData("after-pier", 688)]
    [InlineData("flank", 697)]
    [InlineData("mixed", 701)]
    [InlineData("passing", 701)]
    public void DoNotJumpIntoTheUpperRowOrAtAPassedPair(string name, int pointer)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaLane.HasDivingSchool(frame, pointer));
    }

    [Fact]
    public void OnlyAnActiveLateSlideCanPassUnderTheLastApproachingFish()
    {
        using var frame = Read("last-fish");
        Assert.False(RaceSeaLane.HasLowerLane(frame, 715));
        Assert.True(RaceSeaLane.HasLowerLane(frame, 715, following: true));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0, following: true));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 682, following: true));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 721, following: true));
        Assert.False(RaceSeaLane.HasDivingSchool(frame, 715));
        Cv2.Rectangle(frame, new Rect(552, 132, 120, 96), Scalar.All(0), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 715, following: true));
    }

    [Fact]
    public void OneFishRequiresAFullSurfaceAndAClearWake()
    {
        using var weak = Read("last-fish");
        Cv2.Rectangle(weak, new Rect(708, 390, 180, 54), Scalar.All(0), -1);
        Assert.False(RaceSeaLane.HasLowerLane(weak, 715, following: true));

        using var frame = Read("last-fish");
        Cv2.Rectangle(frame, new Rect(240, 420, 210, 150), new Scalar(10, 174, 217, 255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 715, following: true));
    }

    [Theory]
    [InlineData("near", 715)]
    [InlineData("flank", 697)]
    [InlineData("mixed", 701)]
    [InlineData("diving", 714)]
    [InlineData("platform", 705)]
    [InlineData("deep", 706)]
    public void FollowingCannotOverrideALowFish(string name, int pointer)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaLane.HasLowerLane(frame, pointer, following: true));
    }

    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceTerrain", $"sea-late-{name}", new Rect(0, 0, 144, 80));
        var rows = frame.AsRows<Vec4b>();
        for (int y = 0; y < 80; y++)
        for (int x = 0; x < 144; x++)
            rows[132 + 6 * y][240 + 6 * x] = rows[y][x];
        return frame;
    }
}
