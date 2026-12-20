using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaObstaclesTests
{
    [Theory]
    [InlineData("first-pair", 379)]
    [InlineData("pier", 487)]
    public void LivePointerAndVisiblePairAreBothRequired(string name, int expected)
    {
        using var frame = Read(name, pointer: true);
        int progress = RaceSprings.ProgressX(frame);
        Assert.Equal(expected, progress);
        Assert.True(RaceSeaObstacles.HasRisingSpikes(frame, progress));
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 0));
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 445));
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 528));
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 659));

        // Preserve the shafts while removing the water witness.
        Cv2.Rectangle(frame, new Rect(300, 520, 800, 48), Scalar.All(0), -1);
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, progress));
    }

    [Theory]
    [InlineData("surf", 398, true)]
    [InlineData("low-camera", 422, true)]
    [InlineData("pier-entry", 499, true)]
    [InlineData("behind", 400, false)]
    [InlineData("single", 501, false)]
    public void StopRenewingTheJumpWhenThePairHasPassed(string name, int progress, bool expected)
    {
        using var frame = Read(name);
        Assert.Equal(expected, RaceSeaObstacles.HasRisingSpikes(frame, progress));
    }

    [Theory]
    [InlineData("hanging")]
    [InlineData("mountain")]
    [InlineData("banner")]
    [InlineData("palm")]
    public void OtherVerticalsFailEvenInsideTheProgressWindow(string name)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 395));
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 480));
    }

    // Only the two shaft bands, three water rows and, for lossless captures,
    // two pointer rows. Restore each sampled pixel at its original coordinate.
    private static Mat Read(string name, bool pointer = false)
    {
        var frame = TestFrames.Read("RaceTerrain", $"sea-rise-{name}",
            new Rect(0, 0, pointer ? 518 : 426, pointer ? 27 : 25));
        var rows = frame.AsRows<Vec4b>();
        for (int i = 0; i < 11; i++)
        for (int j = 0; j < 426; j++)
        {
            rows[304 + 10 * i][260 + 2 * j] = rows[i][j];
            rows[382 + 10 * i][260 + 2 * j] = rows[11 + i][j];
        }
        for (int j = 0; j < 33; j++)
        {
            rows[460][320 + 24 * j] = rows[22][j];
            rows[534][320 + 24 * j] = rows[23][j];
            rows[559][320 + 24 * j] = rows[24][j];
        }
        if (pointer)
        {
            for (int j = 0; j < 518; j++)
            {
                rows[39][238 + j] = rows[25][j];
                rows[51][238 + j] = rows[26][j];
            }
        }
        return frame;
    }
}
