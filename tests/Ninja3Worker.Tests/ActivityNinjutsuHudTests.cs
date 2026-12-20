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

    private static Mat RaceGauge(string name) =>
        TestFrames.Read("RaceGauge", name, new Rect(0, 246, 208, 244), new Rect(0, 0, 148, 136));

    private IEnumerable<string> RaceAssets()
    {
        // Always exercise the gauge without any matching character icons.
        yield return assets.FullName;
        string installed = Path.Combine(TestFrames.Root, "assets");
        if (File.Exists(Path.Combine(installed, "ninjutsu-icon.png"))) yield return installed;
    }

    [Fact]
    public void RealRaceHalfFilledBlueIconWaits()
    {
        using var frame = RaceGauge("corner-partial");
        foreach (string path in RaceAssets())
        {
            using var skill = new BattleNinjutsu(NinjutsuMode.Race, path);
            using var reader = new BattleNinjutsuReader(path);
            var buttons = reader.ReadButtons(frame, onRope: false, allowWhiteCharge: true);
            Assert.Null(buttons.FollowUp);
            Assert.Null(skill.ReadPrimary(frame, buttons.Ready, includePortrait: false));
        }
        Assert.Null(WeekendRace.ReadCornerSpell(frame));
    }

    [Theory]
    [InlineData("lower-174512-272")]
    [InlineData("lower-174537-799")]
    [InlineData("lower-174603-308")]
    [InlineData("lower-180500-865")]
    [InlineData("lower-181118-998")]
    [InlineData("lower-181144-379")]
    [InlineData("lower-183117-326")]
    [InlineData("lower-183142-709")]
    [InlineData("lower-183143-369")]
    public void RealRaceLowerGaugeDoesNotRequireABlueTemplateOrAGoldArc(string name)
    {
        using var frame = RaceGauge(name);
        foreach (string path in RaceAssets())
        {
            using var skill = new BattleNinjutsu(NinjutsuMode.Race, path);
            skill.ObserveCharacter(frame, Qpc.Now);
            Assert.Equal(new ScreenPoint(75, 374), skill.ReadPrimary(frame, includePortrait: false));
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
