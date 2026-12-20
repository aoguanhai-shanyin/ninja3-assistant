using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaVolleyTests
{
    [Theory]
    [InlineData("first-red", 521)]
    [InlineData("first-white", 523)]
    [InlineData("second-white", 530)]
    [InlineData("second-red", 530)]
    [InlineData("third-red", 538)]
    [InlineData("first-next", 523)]
    [InlineData("second-next", 530)]
    [InlineData("third-next", 538)]
    [InlineData("last-white", 545)]
    [InlineData("last-red", 545)]
    public void SettledRedAndWhiteTargetsAreRecognizedAcrossTwoRaces(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceSeaVolley.HasVolley(frame, progress));
        Assert.False(RaceSeaVolley.HasVolley(frame, 0));
        Assert.False(RaceSeaVolley.HasVolley(frame, 519));
        Assert.False(RaceSeaVolley.HasVolley(frame, 547));
    }

    [Theory]
    [InlineData("tracking", 528)]
    [InlineData("early", 528)]
    [InlineData("shift", 536)]
    [InlineData("incoming", 532)]
    [InlineData("flash", 520)]
    [InlineData("empty", 526)]
    [InlineData("cave", 530)]
    public void MovingWarningsFlyingArrowsAndOtherScenesStayOut(string name, int progress)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaVolley.HasVolley(frame, progress));
    }

    [Fact]
    public void AVisibleWarningAloneCannotStartAJumpWhenThePointerIsMissing()
    {
        using var frame = Read("lost");
        Assert.True(RaceSeaVolley.HasVolley(frame, 530));
        Assert.False(RaceSeaVolley.HasVolley(frame, 0));
    }

    [Fact]
    public void RequireTheWholeColumnAndOpenWater()
    {
        using var frame = Read("second-white");
        Cv2.Rectangle(frame, new Rect(419, 355, 157, 16), Scalar.All(255), -1);
        Assert.False(RaceSeaVolley.HasVolley(frame, 530));

        using var dry = Read("third-red");
        Cv2.Rectangle(dry, new Rect(594, 390, 361, 127), Scalar.All(0), -1);
        Assert.False(RaceSeaVolley.HasVolley(dry, 538));
    }

    [Fact]
    public void AColumnOfCrossesWithoutTheReticleRingsIsNotAVolley()
    {
        using var frame = Read("empty");
        foreach (int y in new[] { 245, 303, 362, 418, 466 })
        {
            Cv2.Rectangle(frame, new Rect(450, y - 12, 92, 25), new Scalar(0, 140, 190, 255), -1);
            Cv2.Rectangle(frame, new Rect(492, y - 1, 13, 3), Scalar.All(255), -1);
            Cv2.Rectangle(frame, new Rect(497, y - 6, 3, 13), Scalar.All(255), -1);
        }
        Assert.False(RaceSeaVolley.HasVolley(frame, 530));
    }

    // Five horizontal scan lines per reticle followed by an 8 x 21 water grid.
    // These are original pixels, packed without the HUD or any player names.
    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceTerrain", $"volley-{name}", new Rect(0, 0, 157, 33));
        var rows = frame.AsRows<Vec4b>();
        int source = 0;
        foreach (int y in new[] { 245, 303, 362, 418, 466 })
        foreach (int dy in new[] { -8, -3, 0, 3, 8 })
            rows[source++][..157].CopyTo(rows[y + dy][419..576]);
        for (int y = 390; y <= 516; y += 18)
        {
            for (int x = 594; x <= 954; x += 18)
                rows[y][x] = rows[source][(x - 594) / 18];
            source++;
        }
        return frame;
    }
}
