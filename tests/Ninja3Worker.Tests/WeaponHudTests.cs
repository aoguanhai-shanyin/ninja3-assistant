using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeaponHudTests
{
    private static readonly ScreenPoint Main = new(380, 628);
    private static readonly Vec4b White = new(178, 243, 178, 0);

    [Theory]
    [InlineData(1, false, 634, 618, 45)]
    [InlineData(1, true, 634, 669, 45)]
    [InlineData(6, false, 380, 628, 56)]
    [InlineData(7, false, 900, 628, 56)]
    public void ReadyRequiresTwentyFivePaleRays(int slot, bool oni, int x, int y, int radius)
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(140));
        ScreenPoint? Ready() => TeamBattleHud.Ready(frame, oni, slot);
        void Paint(int ray, byte green) => frame.Set(
            y + (int)Math.Round(radius * Math.Sin(ray * Math.Tau / 32)),
            x + (int)Math.Round(radius * Math.Cos(ray * Math.Tau / 32)), new Vec4b(185, green, 185, 0));
        for (int i = 0; i < 24; i++) Paint(i, 240);
        Paint(31, 241);
        Assert.Null(Ready());
        Paint(31, 240);
        Assert.Equal(new ScreenPoint(x, y), Ready());
        if (slot < 6) return;
        for (int offset = -27; offset <= 9; offset += 9)
            frame.Set(y - offset, x + offset, new Vec4b(175, 175, 175, 0));
        Assert.Equal(new ScreenPoint(x, y), Ready());
        frame.Set(y - 27, x + 27, new Vec4b(175, 175, 175, 0));
        Assert.Null(Ready());
    }

    [Fact]
    public void PickedCardNeedsFortyDarkRaysAndBrightArtwork()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(80));
        ScreenPoint? Ready() => TeamBattleHud.Ready(frame, false, 4);
        void PaintRay(int ray)
        {
            for (int radius = 34; radius <= 38; radius += 2)
                frame.Set(568 + (int)Math.Round(radius * Math.Sin(ray * Math.Tau / 48)),
                    634 + (int)Math.Round(radius * Math.Cos(ray * Math.Tau / 48)), new Vec4b(42, 42, 42, 255));
        }
        for (int i = 0; i < 39; i++) PaintRay(i);
        for (int i = 0; i < 65; i++)
            frame.Set(568 + i / 17 * 3, 634 - 24 + i % 17 * 3, new Vec4b(0, 138, 0, 255));
        Assert.Null(Ready());
        PaintRay(47);
        Assert.Equal(new ScreenPoint(634, 568), Ready());
        frame.Set(568, 634 - 24, new Vec4b(0, 137, 0, 255));
        Assert.Null(Ready());
    }

    [Fact]
    public void CompactTimerNeedsFourLongRowsAndBadgeOnPaddedFrame()
    {
        using var storage = new Mat(720, 1320, MatType.CV_8UC4, Scalar.Black);
        using var frame = storage.SubMat(new Rect(17, 0, 1280, 720));
        for (int row = 1; row <= 4; row++)
            for (int col = 11; col < 40; col++)
                Timer(frame, row, col, new(180, 0, 0, 255));
        Badge(frame, 33);
        frame.Set(Main.Y + 22, Main.X + 37, White);
        Assert.False(HayabusaWeapons.HasSecondStageCue(frame, Main));
        Badge(frame, 34);
        Assert.True(HayabusaWeapons.HasSecondStageCue(frame, Main));
        // Columns 38 and 39 are padding, so the remaining 26 samples are too few.
        Timer(frame, 2, 11, default);
        Assert.False(HayabusaWeapons.HasSecondStageCue(frame, Main));
    }

    [Fact]
    public void OutlinedTimerNeedsTwoCyanBandsInsideTheRim()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Badge(frame, 34);
        for (int i = 0; i < 18; i++) Timer(frame, 23, 37 - i, White);
        for (int i = 0; i < 17; i++) Timer(frame, 32, 37 - i, White);
        for (int row = 24; row <= 25; row++)
            for (int i = 0; i < 8; i++) Timer(frame, row, i, new(73, 115, 165, 255));
        Assert.True(HayabusaWeapons.HasSecondStageCue(frame, Main));
        Timer(frame, 25, 7, new(74, 115, 165, 255));
        Assert.False(HayabusaWeapons.HasSecondStageCue(frame, Main));
    }

    [Fact]
    public void CooldownNeedsAnUnbrokenContourIncludingItsLastRow()
    {
        using var storage = new Mat(720, 1320, MatType.CV_8UC4, Scalar.Black);
        using var frame = storage.SubMat(new Rect(17, 0, 1280, 720));
        var glyph = new Rect(Main.X - 2, Main.Y - 11, 5, 21);
        Cv2.Rectangle(frame, glyph, new Scalar(202, 202, 202, 0));
        Assert.True(HayabusaWeapons.HasCenteredCooldown(frame, Main));
        using var bgr = frame.CvtColor(ColorConversionCodes.RGBA2BGR);
        Assert.True(HayabusaWeapons.HasCenteredCooldown(bgr, Main));
        Cv2.Rectangle(frame, new Rect(glyph.X, glyph.Bottom - 1, glyph.Width, 1), Scalar.Black);
        Assert.False(HayabusaWeapons.HasCenteredCooldown(frame, Main));
    }

    private static void Badge(Mat frame, int count)
    {
        for (int i = 0; i < count; i++)
            frame.Set(Main.Y + 22 + i / 12, Main.X + 25 + i % 12, White);
    }

    private static void Timer(Mat frame, int row, int col, Vec4b color) =>
        frame.Set(Main.Y - 82 + row, Main.X - 44 + col * 2, color);
}
