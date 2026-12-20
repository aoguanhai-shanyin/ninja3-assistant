using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class ActivityNinjutsuHudTests : IDisposable
{
    private static readonly Scalar Gold = new(255, 195, 65, 255), White = Scalar.All(248);
    private readonly Mat rgba = new(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
    private readonly DirectoryInfo assets = Directory.CreateTempSubdirectory("activity-hud-");

    public ActivityNinjutsuHudTests() => SyntheticNinjutsuIcons.Write(assets);

    private void Draw(string name, int x, int y)
    {
        using var icon = Cv2.ImRead(Path.Combine(assets.FullName, name + ".png"), ImreadModes.Grayscale);
        using var area = new Mat(rgba, new Rect(x - icon.Width / 2, y - icon.Height / 2, icon.Width, icon.Height));
        Cv2.CvtColor(icon, area, ColorConversionCodes.GRAY2RGBA);
    }

    private void Charge(int x, int y, int radius, int goldDegrees)
    {
        var center = new Point(x, y);
        Cv2.Circle(rgba, center, radius, White, 3);
        if (goldDegrees > 0) Cv2.Ellipse(rgba, center, new Size(radius, radius), 0, 0, goldDegrees, Gold, 3);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(335)]
    [InlineData(360)]
    public void NativeCornerAndBrawlGaugesTakeWhiteMixedAndGold(int goldDegrees)
    {
        Charge(55, 62, 48, goldDegrees);
        Assert.Equal(new ScreenPoint(55, 60), WeekendRace.ReadCornerSpell(rgba));
        rgba.SetTo(Scalar.Black);
        Charge(64, 362, 50, goldDegrees);
        Assert.Equal(new ScreenPoint(64, 362), WeekendBrawl.ReadNinjutsu(rgba));
        Cv2.Circle(rgba, new Point(64, 362), 28, new Scalar(173, 65, 209, 255), -1);
        Assert.Null(WeekendBrawl.ReadNinjutsu(rgba));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(180)]
    [InlineData(360)]
    public void BrawlWalletOcclusionKeepsGoldAndWhiteOnlyForAChargedBlueIcon(int goldDegrees)
    {
        Charge(64, 68, 50, goldDegrees);
        Cv2.Rectangle(rgba, new Rect(70, 0, 60, 44), Scalar.Black, -1);
        Assert.Null(WeekendBrawl.ReadNinjutsu(rgba));
        Cv2.Circle(rgba, new Point(64, 68), 26, new Scalar(42, 169, 237, 255), -1);
        Assert.Equal(new ScreenPoint(64, 68), WeekendBrawl.ReadNinjutsu(rgba));
        Cv2.Rectangle(rgba, new Rect(10, 0, 50, 66), Scalar.Black, -1);
        Assert.Null(WeekendBrawl.ReadNinjutsu(rgba));
    }

    [Fact]
    public void AnIncompleteGoldenCornerIsNotReady()
    {
        Cv2.Ellipse(rgba, new Point(55, 62), new Size(48, 48), 0, 0, 170, Gold, 3);
        Assert.Null(WeekendRace.ReadCornerSpell(rgba));
    }

    [Fact]
    public void CompactArcNeedsTheWholeRingEvenWhenHalfAlreadyHasEnoughWhitePixels()
    {
        Cv2.Ellipse(rgba, new Point(55, 62), new Size(42, 42), 0, 0, 180, White, 3);
        Assert.Null(WeekendRace.ReadCornerSpell(rgba));
        Charge(55, 62, 42, 0);
        Assert.Equal(new ScreenPoint(55, 60), WeekendRace.ReadCornerSpell(rgba));
        rgba.SetTo(White);
        Assert.Null(WeekendRace.ReadCornerSpell(rgba));
    }

    [LocalRaceFrames]
    [InlineData("blade-185-early.png")]
    public void RealRaceHalfFilledBlueIconWaits(string frame)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Frames, "race-152", frame));
        Assert.False(bgr.Empty());
        Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
        using var skill = new BattleNinjutsu(NinjutsuMode.Race, Path.Combine(Root!, "assets"));
        using var reader = new BattleNinjutsuReader(Path.Combine(Root!, "assets"));
        var buttons = reader.ReadButtons(rgba, onRope: false, allowWhiteCharge: true);
        Assert.Null(buttons.FollowUp);
        Assert.Null(skill.ReadPrimary(rgba, buttons.Ready, includePortrait: false));
        Assert.Null(WeekendRace.ReadCornerSpell(rgba));
    }

    [LocalRaceFrames]
    [InlineData("race-152", "174512-272")]
    [InlineData("race-152", "174537-799")]
    [InlineData("race-152", "174603-308")]
    [InlineData("race-152", "180500-865")]
    [InlineData("weekend-185", "181118-998")]
    [InlineData("weekend-185", "181144-379")]
    [InlineData("weekend-185", "183117-326")]
    [InlineData("weekend-185", "183142-709")]
    [InlineData("weekend-185", "183143-369")]
    public void RealRaceLowerGaugeDoesNotRequireABlueTemplateOrAGoldArc(string folder, string frame)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Frames, folder, $"spell-{frame}.png"));
        Assert.False(bgr.Empty());
        Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
        using var skill = new BattleNinjutsu(NinjutsuMode.Race, Path.Combine(Root!, "assets"));
        skill.ObserveCharacter(rgba, Qpc.Now);
        Assert.Equal(new ScreenPoint(75, 374), skill.ReadPrimary(rgba, includePortrait: false));
    }

    private const string Frames = "tests/fixtures/evidence/2026-12-19";

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalRaceFramesAttribute : TheoryAttribute
    {
        public LocalRaceFramesAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Frames, "race-152", "spell-174512-272.png")) ||
                !File.Exists(Path.Combine(root, Frames, "weekend-185", "spell-181118-998.png")))
                Skip = "需要 152 和 185 竞速左下忍术的本地实拍。";
        }
    }

    [Fact]
    public void XumiWithoutItsOwnPrimaryCanContinueAPurpleCombo()
    {
        Draw("ninjutsu-purple-chain", 82, 338);
        using var reader = new BattleNinjutsuReader(assets.FullName, XumiCombat.ReadyNinjutsu);
        var purple = new Scalar(226, 90, 219, 255);
        Cv2.Circle(rgba, new Point(175, 326), 5, purple, -1);
        Assert.Null(reader.ReadButtons(rgba, false).FollowUp);
        Cv2.Circle(rgba, new Point(174, 359), 5, purple, -1);
        var buttons = reader.ReadButtons(rgba, false);
        Assert.Null(buttons.Ready);
        Assert.Equal(new ScreenPoint(82, 338), buttons.FollowUp);
    }

    [Fact]
    public void SnowAcceptsWhiteButDoesNotRetryDuringASpentDragon()
    {
        using var combat = new WarmSnowCombat(assets.FullName, multiplayer: true);
        var controls = new WarmSnowBattleControls(false, default, default, default);
        Charge(64, 68, 50, 0);
        Assert.Equal(new ScreenPoint(64, 68), combat.Read(rgba, controls).Ready);
        Draw("hayabusa-relay-dragon", 82, 338);
        var spent = combat.Read(rgba, controls);
        Assert.Null(spent.Ready);
        Assert.Null(spent.FollowUp);
        Charge(82, 338, 64, 0);
        Assert.Equal(new ScreenPoint(82, 338), combat.Read(rgba, controls).Ready);
        Cv2.Circle(rgba, new Point(164, 287), 5, new Scalar(42, 169, 237, 255), -1);
        Assert.Equal(new ScreenPoint(82, 338), combat.Read(rgba, controls).FollowUp);
    }

    [Fact]
    public void LearnedHayabusaPrefersLowerWhiteGaugeToPortraitAndRejectsFlash()
    {
        using var reader = new BattleNinjutsuReader(assets.FullName);
        using var runes = new HayabusaRelayNinjutsu(assets.FullName);
        Charge(55, 62, 48, 360);
        Assert.Null(HayabusaTrialView.PolicyNinjutsu(rgba, reader, runes).Ready);
        Charge(74, 335, 54, 0);
        Assert.Equal(new ScreenPoint(74, 335), HayabusaTrialView.PolicyNinjutsu(rgba, reader, runes).Ready);
        rgba.SetTo(White);
        Assert.Null(HayabusaTrialView.PolicyNinjutsu(rgba, reader, runes).Ready);
    }

    public void Dispose()
    {
        rgba.Dispose();
        assets.Delete(true);
    }
}
