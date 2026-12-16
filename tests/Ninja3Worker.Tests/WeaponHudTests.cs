using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeaponHudTests
{
    private static readonly ScreenPoint Main = new(380, 628);
    private static readonly ScreenPoint Sub = new(900, 628);
    private static readonly Vec4b White = new(178, 243, 178, 0);
    private static void BossBar(Mat hud, bool visible = true) =>
        Cv2.Rectangle(hud, new Rect(450, 67, 350, 12), visible ? new Scalar(245, 18, 12, 255) : Scalar.Black, -1);

    [Theory]
    [InlineData(380)]
    [InlineData(900)]
    public void BossBarIsRequiredOnTheCurrentFrameForBothStages(int x)
    {
        var weapon = new ScreenPoint(x, 628);
        using var kernel = new BattleKernel(null);
        using var weekend = new BattleKernel(null, requireBossBar: false);
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Circle(hud, new(x, 628), 50, Scalar.White, 8);
        long start = Qpc.Now;
        ScreenPoint? At(int ms) => kernel.Weapons.Observe(hud, null, start + Qpc.Milliseconds(ms),
            innerY: 618, singleReadyFrame: true);
        Assert.Null(At(0));
        Assert.Equal(weapon, weekend.Weapons.Observe(hud, null, start, innerY: 618, singleReadyFrame: true));
        var link = new ScreenPoint(634, 618);
        Cv2.Circle(hud, new(link.X, link.Y), 43, Scalar.White, 5);
        Assert.Equal(link, At(100));
        kernel.Weapons.Accepted(link, Task.FromResult(true));
        BossBar(hud);
        Assert.Equal(weapon, At(200));
        kernel.Weapons.Accepted(weapon, Task.FromResult(true));
        BossBar(hud, false);
        DrawRecast(hud, weapon);
        Assert.Null(At(900));
        Assert.Null(kernel.Weapons.SecondStageOffer);
        BossBar(hud);
        Assert.Equal(weapon, At(950));
        Assert.Equal(weapon, kernel.Weapons.SecondStageOffer);
    }

    private static void DrawRecast(Mat hud, ScreenPoint point)
    {
        Cv2.Rectangle(hud, new Rect(point.X + 21, point.Y + 19, 24, 29), Scalar.Black, -1);
        Cv2.Rectangle(hud, new Rect(point.X + 26, point.Y + 24, 5, 16), Scalar.White, -1);
        Cv2.Rectangle(hud, new Rect(point.X - 35, point.Y - 66, 70, 6), Scalar.White, -1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwitchingWeaponsWaitsOneSecondFromTheLastStageButDoesNotHoldLinks(bool subFirst)
    {
        var first = subFirst ? Sub : Main;
        var other = subFirst ? Main : Sub;
        var link = new ScreenPoint(634, 618);
        var weapons = new HayabusaWeapons(allowSecondStage: true);
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        long start = Qpc.Now;
        ScreenPoint? At(int ms) => weapons.Observe(hud, null, start + Qpc.Milliseconds(ms), 618, singleReadyFrame: true);
        void Ready(ScreenPoint p) => Cv2.Circle(hud, new(p.X, p.Y), 50, Scalar.White, 8);

        BossBar(hud);
        Ready(first);
        Assert.Equal(first, At(0));
        weapons.Accepted(first, Task.FromResult(true));
        Ready(other);
        Assert.Null(At(100));
        Cv2.Circle(hud, new(link.X, link.Y), 43, Scalar.White, 5);
        Assert.Equal(link, At(200));
        weapons.Accepted(link, Task.FromResult(true));

        // Only the weapon with a fresh badge and timer can continue its cast.
        DrawRecast(hud, first);
        Assert.Null(At(649));
        Assert.Equal(first, At(650));
        Assert.Equal(first, weapons.SecondStageOffer);
        weapons.Accepted(first, Task.FromResult(true));
        hud.SetTo(Scalar.Black);
        BossBar(hud);
        Ready(other);
        Assert.Null(At(1649));
        Assert.Equal(other, At(1650));
        Assert.Null(weapons.SecondStageOffer);
        weapons.Accepted(other, Task.FromResult(true));
        weapons.Reset();
        Ready(first);
        Assert.Equal(Main, At(1750));
    }

    [Theory]
    [InlineData(380)]
    [InlineData(900)]
    public void AReturningUnspentWeaponCanRetryOnceAfterTheRadialShade(int x)
    {
        var weapon = new ScreenPoint(x, 628);
        var weapons = new HayabusaWeapons(allowSecondStage: true) { RetryUnspent = true };
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        BossBar(hud);
        Cv2.Circle(hud, new(x, 628), 50, Scalar.White, 8);
        using var icon = hud.SubMat(new Rect(x - 16, 612, 32, 32));
        icon.SetTo(new Scalar(250, 170, 70, 255));
        long start = Qpc.Now;
        ScreenPoint? At(int ms) => weapons.Observe(hud, null, start + Qpc.Milliseconds(ms),
            innerY: null, confirmCooldown: true, singleReadyFrame: true);
        Assert.Equal(weapon, At(0));
        weapons.Accepted(weapon, Task.FromResult(true));
        icon.SetTo(Scalar.Black);
        Assert.Null(At(200));
        Assert.Null(At(1000));
        icon.SetTo(new Scalar(250, 170, 70, 255));
        BossBar(hud, false);
        Assert.Null(At(1100));
        BossBar(hud);
        Assert.Equal(weapon, At(1200));
        Assert.Equal(weapon, weapons.RetryOffer);
        Assert.Null(weapons.SecondStageOffer);
        weapons.Accepted(weapon, Task.FromResult(true));
        Assert.Null(At(2300));
        Assert.Null(At(5000));
    }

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
