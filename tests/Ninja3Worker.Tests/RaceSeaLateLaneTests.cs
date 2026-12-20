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
