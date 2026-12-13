using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaNinjutsuTests
{
    [Fact]
    public void APrimaryRetryWaitsWhileAnExistingFeatherCanContinue()
    {
        using var rgba = new Mat();
        ScreenPoint primary = new(55, 62), feather = new(72, 340);
        Assert.Null(HayabusaTrialView.SelectNinjutsu(rgba, (primary, null), null, false).Point);
        Assert.Equal((primary, true), HayabusaTrialView.SelectNinjutsu(rgba, (primary, null), null, true));
        Assert.Equal((feather, false), HayabusaTrialView.SelectNinjutsu(rgba, (primary, feather), null, false));
    }

    private const string Runes = "tests/fixtures/evidence/2026-12-10/hayabusa-185/round01-relay-runes.png";
    private const string Dragon = "assets/hayabusa-relay-dragon.png";
    private const string LowerHud = "tests/fixtures/evidence/2026-12-11/hayabusa-185/survival-ninjutsu";

    [LocalLowerHud]
    [InlineData("top", 0)]
    [InlineData("lower-335", 335)]
    [InlineData("first-animation", 0)]
    [InlineData("lower-374-gold", 374)]
    [InlineData("lower-374-white", 374)]
    [InlineData("second-flash", 0)]
    [InlineData("rune-animation", 0)]
    public void LearnedCastUsesOnlyTheLowerChargedButton(string name, int expectedY)
    {
        using var pixels = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        using var area = new Mat(pixels, new Rect(0, 0, 180, 440));
        using var hud = Cv2.ImRead(Path.Combine(Root!, LowerHud, name + ".png"));
        Cv2.CvtColor(hud, area, ColorConversionCodes.BGR2RGBA);
        using var reader = new BattleNinjutsuReader(Path.Combine(Root!, "assets"));
        using var runes = new HayabusaRelayNinjutsu(Path.Combine(Root!, "assets"));
        Assert.Equal(expectedY, HayabusaTrialView.PolicyNinjutsu(pixels, reader, runes).Ready?.Y ?? 0);
    }

    [LocalRunes]
    public async Task SurvivalTrainingWaitsPastTenMinutesAndDistinguishesItsWatchdogFromSettlement()
    {
        List<string> notices = [];
        using var policy = new HayabusaTrial(Path.Combine(Root!, "assets"), null!, null!, false, notices.Add);
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        policy.EnableSurvivalTraining();
        long start = Qpc.Now;
        var blank = new byte[1280 * 720 * 4];
        FrameStamp Stamp(int at) => new(1, 0, start + Qpc.Milliseconds(at));
        foreach (int elapsed in new[] { 0, 600_010, 1_070_000 })
        {
            policy.Recognize(Stamp(elapsed), blank);
            policy.Decide(Stamp(elapsed), touch);
            Assert.False(policy.Completion.IsCompleted);
        }
        policy.Decide(Stamp(1_080_010), touch);
        Assert.True(policy.Completion.IsCompletedSuccessfully);
        Assert.Contains("隼白生存训练已到达十八分钟保护时限。", notices);
    }

    [LocalRunes]
    public void VisibleRunesCanContinueForTheCurrentPlayer()
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Runes));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var relay = new HayabusaRelayNinjutsu(Path.Combine(Root!, "assets"));
        ScreenPoint primary = new(55, 62);
        var step = HayabusaTrialView.SelectNinjutsu(rgba, (primary, null), relay, false);
        Assert.NotNull(step.Point);
        Assert.InRange(step.Point.Value.Y, 325, 355);
        Assert.False(step.Primary);
        // Spent runes leave the dragon icon visible until the animation ends.
        Cv2.Rectangle(rgba, new Rect(135, 240, 100, 190), Scalar.Black, -1);
        Assert.Null(HayabusaTrialView.SelectNinjutsu(rgba, (primary, null), relay, true).Point);
    }

    private static string? Root => FindRoot();

    private static string? FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Ninja3Assistant.slnx"))) return directory.FullName;
        return null;
    }

    private sealed class LocalRunesAttribute : FactAttribute
    {
        public LocalRunesAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Runes)) || !File.Exists(Path.Combine(root, Dragon)))
                Skip = "需要 185 训练所接力分招截图和蓝龙图标。";
        }
    }

    private sealed class LocalLowerHudAttribute : TheoryAttribute
    {
        public LocalLowerHudAttribute()
        {
            if (Root is not { } root || !Directory.Exists(Path.Combine(root, LowerHud)) || !File.Exists(Path.Combine(root, Dragon)))
                Skip = "需要 185 训练所首发、空环及追击 HUD 截图。";
        }
    }
}
