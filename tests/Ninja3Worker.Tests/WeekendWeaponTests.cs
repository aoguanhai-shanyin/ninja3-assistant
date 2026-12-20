using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendWeaponTests
{
    private static readonly ScreenPoint Left = new(380, 628), Right = new(900, 628);
    private static HayabusaWeapons Reader() =>
        new(allowSecondStage: true, requireBossBar: false) { MultiplayerRace = true };

    [FrameFact("switch", "left-lit", "left-still-lit", "left-persisting")]
    public void ADeliveredButStillLitWeaponCanRetryAfterTheSwitchAnimation()
    {
        using var pulse = Read("switch");
        using var ready = Read("left-lit");
        using var still = Read("left-still-lit");
        using var later = Read("left-persisting");
        var weapons = Reader();
        long t = Qpc.Now;
        ScreenPoint? At(Mat hud, int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms),
            innerY: null, confirmCooldown: true);
        Assert.Null(At(pulse, 0));
        Assert.Equal(Left, At(pulse, 100));
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 200; ms < 1100; ms += 100) Assert.Null(At(ready, ms));
        Assert.Null(weapons.CooldownConfirmed);
        Assert.Equal(Left, At(still, 1100));
        Assert.Equal(Left, weapons.RetryOffer);
        Assert.Null(weapons.SecondStageOffer);
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 1200; ms < 3100; ms += 100) Assert.Null(At(later, ms));
        Assert.Equal(Left, At(later, 3100));
        Assert.Equal(2, weapons.RaceRetryNumber);
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 3200; ms <= 5200; ms += 100) Assert.Null(At(later, ms));
    }

    [FrameFact("shift-dark", "shift-wedge", "shift-lit", "shift-stable",
        "bloom", "bloom-end", "bloom-clear")]
    public void AnExpandingOrShadedIconIsNotYetAStableFirstPress()
    {
        Check("shift-dark", "shift-wedge", "shift-lit", "shift-stable");
        Check("bloom", "bloom-end", "bloom-clear", "bloom-clear");

        static void Check(params string[] names)
        {
            var weapons = Reader();
            long start = Qpc.Now;
            for (int i = 0; i < names.Length; ++i)
            {
                using var hud = Read(names[i]);
                var offer = weapons.Observe(hud, null, start + Qpc.Milliseconds(i * 140),
                    innerY: null, confirmCooldown: true);
                if (i == names.Length - 1) Assert.Equal(Left, offer);
                else Assert.Null(offer);
            }
        }
    }

    [FrameFact("shift-wedge", "shift-stable", "bloom", "bloom-clear", "bloom-done")]
    public void TwoIdenticalAnimationFramesStillAllowThePromptRetry()
    {
        Check("shift-wedge", "shift-stable");
        Check("bloom", "bloom-clear");

        static void Check(string animation, string clear)
        {
            using var pulse = Read(animation);
            using var lit = Read(clear);
            using var cooldown = Read("bloom-done");
            var weapons = Reader();
            long start = Qpc.Now;
            ScreenPoint? At(Mat frame, int ms) => weapons.Observe(frame, null,
                start + Qpc.Milliseconds(ms), innerY: null, confirmCooldown: true);
            Assert.Null(At(pulse, 0));
            Assert.Equal(Left, At(pulse, 100));
            weapons.Accepted(Left, Task.FromResult(true));
            for (int t = 200; t < 1100; t += 100) Assert.Null(At(lit, t));
            Assert.Equal(Left, At(lit, 1100));
            Assert.Equal(Left, weapons.RetryOffer);
            weapons.Accepted(Left, Task.FromResult(true));
            Assert.Null(At(cooldown, 1200));
            Assert.Equal(Left, weapons.CooldownConfirmed);
            for (int t = 1300; t <= 4100; t += 100) Assert.Null(At(cooldown, t));
        }
    }

    [FrameFact("152-switch-glow", "152-switch-fading", "152-switch-lit", "152-switch-steady",
        "152-switch-still", "152-switch-one-second", "152-switch-cooled")]
    public void SwitchShadeAndWhitePulseCanFadeTogetherWithoutLosingTheRetry()
    {
        // The first saved frame is 5 ms after SDK delivery. Replay the pulse
        // twice, then use the recorded gaps between the remaining fresh frames.
        foreach (var slot in new[] { Left, Right })
        {
            var weapons = Reader();
            long start = Qpc.Now;
            ScreenPoint? At(string name, int ms)
            {
                using var image = Slot(slot, "152-switch-" + name);
                return weapons.Observe(image, null, start + Qpc.Milliseconds(ms), null, confirmCooldown: true);
            }

            Assert.Null(At("glow", 0));
            Assert.Equal(slot, At("glow", 33));
            weapons.Accepted(slot, Task.FromResult(true));
            Assert.Null(At("fading", 265));
            Assert.Null(At("lit", 503));
            Assert.Null(At("steady", 738));
            Assert.Null(At("still", 971));
            Assert.Equal(slot, At("one-second", 1200));
            Assert.Equal(slot, weapons.RetryOffer);
            Assert.Equal(1, weapons.RaceRetryNumber);
            weapons.Accepted(slot, Task.FromResult(true));
            Assert.Null(At("cooled", 1500));
            Assert.Equal(slot, weapons.CooldownConfirmed);
        }
    }

    [Theory]
    [InlineData("pulse", true)]
    [InlineData("brightening-badge", false)]
    [InlineData("inner-badge", false)]
    [InlineData("changed-glyph", false)]
    public void ADisappearingRimOnlyAffectsTheOutermostBadgeSamples(string change, bool retry)
    {
        using var initial = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(85, 85, 85, 255));
        Cv2.Circle(initial, new(380, 628), 50, Scalar.White, 8);
        var lit = new Vec4b(165, 165, 165, 255);
        var dim = new Vec4b(85, 85, 85, 255);
        // The existing glyph remains visible outside the upper-left switch shade.
        for (int y = 8; y <= 24; y += 8)
            for (int x = -16; x <= 16; x += 8)
                initial.Set(Left.Y + y, Left.X + x, lit);
        using var stable = initial.Clone();
        for (int y = -16; y <= -8; y += 8)
            for (int x = -24; x <= 0; x += 8)
                stable.Set(Left.Y + y, Left.X + x, lit);
        var edge = change == "brightening-badge" ? stable : initial;
        edge.Set(Left.Y + 32, Left.X + 23, lit);
        edge.Set(Left.Y + 29, Left.X + 26, lit);
        edge.Set(Left.Y + 32, Left.X + 26, lit);
        if (change == "inner-badge") initial.Set(Left.Y + 26, Left.X + 23, lit);
        if (change == "changed-glyph") stable.Set(Left.Y + 8, Left.X + 8, dim);

        var weapons = Reader();
        long start = Qpc.Now;
        ScreenPoint? At(Mat hud, int ms) => weapons.Observe(hud, null, start + Qpc.Milliseconds(ms),
            innerY: null, confirmCooldown: true);
        Assert.Null(At(initial, 0));
        Assert.Equal(Left, At(initial, 100));
        weapons.Accepted(Left, Task.FromResult(true));
        for (int t = 200; t < 1100; t += 100) Assert.Null(At(stable, t));
        Assert.Equal(retry ? Left : (ScreenPoint?)null, At(stable, 1100));
    }

    [FrameFact("retry-wait", "retry-late", "retry-long")]
    public void UnspentWeaponKeepsCheckingWithBoundedBackoffUntilTheGameResponds()
    {
        using var ready = Read("retry-wait");
        using var later = Read("retry-late");
        using var still = Read("retry-long");
        var weapons = Reader();
        long start = Qpc.Now;
        for (int ms = 0; ms <= 18000; ms += 100)
        {
            var frame = ms < 6000 ? ready : ms < 8000 ? later : still;
            var offer = weapons.Observe(frame, null, start + Qpc.Milliseconds(ms),
                innerY: null, confirmCooldown: true);
            if (ms is 100 or 1100 or 3100 or 7100 or 11100 or 15100)
            {
                Assert.Equal(Left, offer);
                Assert.Equal(ms != 100, weapons.RetryOffer == Left);
                Assert.Equal(Array.IndexOf(new[] { 100, 1100, 3100, 7100, 11100, 15100 }, ms),
                    weapons.RaceRetryNumber);
                weapons.Accepted(Left, Task.FromResult(true));
            }
            else Assert.Null(offer);
        }
    }

    [Theory]
    [InlineData("missing-receipt")]
    [InlineData("stale")]
    [InlineData("other-mode")]
    [InlineData("changed")]
    [InlineData("cooldown")]
    [InlineData("charge")]
    public void BareRimsCannotSustainRetriesWithoutAnIdentifiableWeapon(string reason)
    {
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(85, 85, 85, 255));
        Cv2.Circle(hud, new(380, 628), 50, Scalar.White, 8);
        using var changed = hud.Clone();
        if (reason == "changed")
            Cv2.Rectangle(changed, new Rect(360, 608, 41, 41), Scalar.White, -1);
        if (reason == "cooldown")
            Cv2.Rectangle(changed, new Rect(375, 615, 11, 26), new Scalar(12, 240, 0, 255), -1);
        if (reason == "charge")
        {
            Cv2.Rectangle(changed, new Rect(401, 647, 24, 29), Scalar.Black, -1);
            Cv2.Rectangle(changed, new Rect(409, 651, 5, 19), Scalar.White, -1);
        }
        var weapons = Reader();
        if (reason == "other-mode")
        {
            weapons.MultiplayerRace = false;
            weapons.RetryUnspent = true;
        }
        long start = Qpc.Now;
        for (int ms = 0; ms <= 10000; ms += 100)
        {
            if (reason == "stale" && ms is >= 3200 and <= 3600) continue;
            var offer = weapons.Observe(ms == 3200 ? changed : hud, null, start + Qpc.Milliseconds(ms),
                innerY: null, confirmCooldown: true);
            if (ms is 100 or 1100)
            {
                Assert.Equal(Left, offer);
                weapons.Accepted(Left, ms == 1100 && reason == "missing-receipt" ? null : Task.FromResult(true));
            }
            else Assert.Null(offer);
        }
    }

    [FrameFact("right-ready", "switch", "both-cd")]
    public void BothGreenCountdownsAreConfirmedOnlyAfterTheirOwnReceipt()
    {
        using var first = Read("right-ready");
        using var second = Read("switch");
        using var cooling = Read("both-cd");
        var weapons = Reader();
        long t = Qpc.Now;
        ScreenPoint? At(Mat hud, int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms),
            innerY: null, confirmCooldown: true);
        Assert.Null(At(first, 0));
        Assert.Equal(Right, At(first, 100));
        weapons.Accepted(Right, Task.FromResult(true));
        Assert.Null(At(second, 200));
        Assert.Equal(Right, weapons.CooldownConfirmed);
        for (int ms = 300; ms <= 1000; ms += 100) Assert.Null(At(second, ms));
        Assert.Equal(Left, At(second, 1100));
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(cooling, 1200));
        Assert.Equal(Left, weapons.CooldownConfirmed);
        for (int ms = 1300; ms <= 4300; ms += 100) Assert.Null(At(cooling, ms));
        Assert.Null(weapons.CooldownConfirmed);
    }

    [Fact]
    public void OtherWeaponGetsItsTurnBeforeThePromptRetry()
    {
        // Keep the rim off a black background so it cannot double as a dark charge badge.
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(85, 85, 85, 255));
        foreach (var point in new[] { Left, Right })
            Cv2.Circle(hud, new(point.X, point.Y), 50, Scalar.White, 8);
        var weapons = Reader();
        long t = Qpc.Now;
        ScreenPoint? At(int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms),
            innerY: null, confirmCooldown: true);
        Assert.Null(At(0));
        Assert.Equal(Left, At(100));
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 200; ms <= 1000; ms += 100) Assert.Null(At(ms));
        Assert.Equal(Right, At(1150));
        weapons.Accepted(Right, Task.FromResult(true));
        Cv2.Circle(hud, new(Right.X, Right.Y), 60, Scalar.Black, -1);
        for (int ms = 1250; ms < 2150; ms += 100) Assert.Null(At(ms));
        Assert.Equal(Left, At(2150));
        Assert.Equal(Left, weapons.RetryOffer);
        weapons.Accepted(Left, Task.FromResult(true));
        for (int ms = 2250; ms < 5400; ms += 100) Assert.Null(At(ms));
    }

    [FrameFact("left-16", "left-16-1", "left-16-2", "left-16-3", "left-16-4", "left-16-5")]
    public void MissedLeftCastRetainsItsIdentityAcrossThePulse()
    {
        var weapons = Reader();
        long start = Qpc.Now;
        int[] ms = [0, 345, 683, 1033, 1364, 1696];
        for (int i = 0; i < ms.Length; i++)
        {
            using var hud = Read(i == 0 ? "left-16" : $"left-16-{i}");
            var offered = weapons.Observe(hud, null, start + Qpc.Milliseconds(ms[i]), null, confirmCooldown: true);
            if (i is 1 or 4)
            {
                Assert.Equal(Left, offered);
                Assert.Equal(i == 4, weapons.RetryOffer == Left);
                weapons.Accepted(Left, Task.FromResult(true));
            }
            else Assert.Null(offered);
        }
    }

    [Fact]
    public void AFlashingRimCannotOverrideTheGreenCountdown()
    {
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Circle(hud, new(380, 628), 50, Scalar.White, 8);
        Cv2.Rectangle(hud, new Rect(375, 615, 11, 26), new Scalar(12, 240, 0, 255), -1);
        var weapons = Reader();
        long t = Qpc.Now;
        Assert.False(HayabusaWeapons.HasCenteredCooldown(hud, Left));
        Assert.True(HayabusaWeapons.HasRaceCooldown(hud, Left));
        for (int i = 0; i <= 12; i++)
            Assert.Null(weapons.Observe(hud, null, t + Qpc.Milliseconds(100 * i), null, confirmCooldown: true));
    }

    [Theory]
    [InlineData("no-receipt")]
    [InlineData("charge")]
    [InlineData("changed")]
    [InlineData("stale")]
    public void RetryRequiresContinuousEvidenceOfTheSameUnspentWeapon(string reason)
    {
        // Keep the rim off a black background so it cannot double as a dark charge badge.
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(85, 85, 85, 255));
        Cv2.Circle(hud, new(380, 628), 50, Scalar.White, 8);
        if (reason == "charge")
        {
            Cv2.Rectangle(hud, new Rect(401, 647, 24, 29), Scalar.Black, -1);
            Cv2.Rectangle(hud, new Rect(409, 651, 5, 19), Scalar.White, -1);
        }
        var weapons = Reader();
        long t = Qpc.Now;
        ScreenPoint? At(int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms), null, confirmCooldown: true);
        Assert.Null(At(0));
        Assert.Equal(Left, At(100));
        weapons.Accepted(Left, reason == "no-receipt" ? null : Task.FromResult(true));
        if (reason == "changed")
            Cv2.Rectangle(hud, new Rect(360, 608, 41, 41), new Scalar(145, 145, 145, 255), -1);
        for (int ms = reason == "stale" ? 600 : 200; ms < 4200; ms += 100) Assert.Null(At(ms));
    }

    [FrameFact("152-172741-922", "152-172807-435", "152-172832-959", "152-172858-485",
        "152-172923-984", "152-173318-976", "152-173319-332", "152-173250-446")]
    public void LeftSlotRecoversAfterTwoDeliveredPressesAndFreshStableEvidence()
    {
        // Match 35 supplied five still-lit samples over 102 s. Replay them with
        // explicit gaps, a normal badge shimmer and a later real cooldown.
        using var first = Read("152-172741-922");
        using var second = Read("152-172807-435");
        using var third = Read("152-172832-959");
        using var fourth = Read("152-172858-485");
        using var last = Read("152-172923-984");
        using var shimmer = Read("152-173250-446");
        using var lit = Read("152-173318-976");
        using var spent = Read("152-173319-332");
        var weapons = Reader();
        long t = Qpc.Now;
        ScreenPoint? At(Mat hud, int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms),
            innerY: null, confirmCooldown: true);
        Assert.Null(At(first, 0));
        Assert.Equal(Left, At(first, 100));
        weapons.Accepted(Left, Task.FromResult(true));
        for (int i = 200; i < 1100; i += 100) Assert.Null(At(first, i));
        Assert.Equal(Left, At(first, 1100));
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(shimmer, 1200));
        Assert.Null(At(second, 4500));
        Assert.Equal(Left, At(second, 4600));
        Assert.Equal(Left, weapons.RetryOffer);
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(third, 28500));
        Assert.Equal(Left, At(third, 28600));
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(fourth, 54000));
        Assert.Equal(Left, At(fourth, 54100));
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(last, 102000));
        Assert.Equal(Left, At(last, 102100));
        weapons.Accepted(Left, Task.FromResult(true));
        Assert.Null(At(lit, 102200));
        Assert.Null(At(spent, 102300));
        Assert.Equal(Left, weapons.CooldownConfirmed);
        for (int i = 102400; i < 110000; i += 100) Assert.Null(At(spent, i));
    }

    [FrameFact("152-173317-904", "152-173318-976", "152-173319-332", "152-173250-800")]
    public void BothOuterSlotsNeedFreshUnchargedEvidenceAfterAShortOcclusion()
    {
        foreach (var point in new[] { Left, Right })
        {
            using var lit = Slot(point, "152-173317-904");
            using var pulse = Slot(point, "152-173318-976");
            using var stable = Slot(point, "152-173250-800");
            using var spent = Slot(point, "152-173319-332");
            using var covered = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
            using var different = stable.Clone();
            Cv2.Rectangle(different, new Rect(point.X - 29, point.Y - 25, 50, 56), new Scalar(85, 85, 85, 255), -1);
            using var charged = stable.Clone();
            Cv2.Rectangle(charged, new Rect(point.X + 21, point.Y + 19, 24, 29), Scalar.Black, -1);
            Cv2.Rectangle(charged, new Rect(point.X + 29, point.Y + 23, 5, 19), Scalar.White, -1);
            var weapons = Reader();
            long t = Qpc.Now;
            ScreenPoint? At(Mat hud, int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms),
                innerY: null, confirmCooldown: true);

            Assert.Null(At(lit, 0));
            Assert.Equal(point, At(lit, 100));
            weapons.Accepted(point, Task.FromResult(true));
            Assert.Null(At(covered, 200));
            Assert.Null(At(different, 1300));
            Assert.Null(At(different, 1400));
            Assert.Null(At(charged, 1500));
            Assert.Null(At(charged, 1600));
            Assert.Null(At(covered, 1700));
            Assert.Null(At(lit, 1800));
            Assert.Equal(point, At(pulse, 1900));
            Assert.Equal(1, weapons.RaceRetryNumber);
            weapons.Accepted(point, Task.FromResult(true));
            Assert.Null(At(spent, 2100));
            Assert.Equal(point, weapons.CooldownConfirmed);
            Assert.Null(At(stable, 28000));
            Assert.Equal(point, At(stable, 28100));
            Assert.Equal(0, weapons.RaceRetryNumber);
            Assert.Null(weapons.RetryOffer);
        }
    }

    [FrameFact("152-173317-904")]
    public void OnlyADeliveredSecondStageMayRetireTheFirstStageRetry()
    {
        foreach (var point in new[] { Left, Right })
        {
            using var lit = Slot(point, "152-173317-904");
            using var cue = lit.Clone();
            Cv2.Rectangle(cue, new Rect(point.X + 21, point.Y + 19, 24, 29), Scalar.Black, -1);
            Cv2.Rectangle(cue, new Rect(point.X + 26, point.Y + 24, 5, 16), Scalar.White, -1);
            Cv2.Rectangle(cue, new Rect(point.X - 35, point.Y - 66, 70, 6), Scalar.White, -1);
            Assert.True(HayabusaWeapons.HasSecondStageCue(cue, point));
            Assert.False(HayabusaWeapons.HasSecondStageCue(lit, point));

            foreach (bool? second in new bool?[] { null, false, true })
            {
                var weapons = Reader();
                long t = Qpc.Now;
                ScreenPoint? At(Mat hud, int ms) => weapons.Observe(hud, null, t + Qpc.Milliseconds(ms),
                    innerY: null, confirmCooldown: true);
                Assert.Null(At(lit, 0));
                Assert.Equal(point, At(lit, 100));
                weapons.Accepted(point, Task.FromResult(true));
                Assert.Null(At(cue, 200)); // Still too early to request the second stage.
                if (second.HasValue)
                {
                    Assert.Equal(point, At(cue, 800));
                    Assert.Equal(point, weapons.SecondStageOffer);
                    Assert.Null(weapons.RetryOffer);
                    weapons.Accepted(point, Task.FromResult(second.Value));
                    if (second.Value)
                    {
                        Assert.Null(At(cue, 900));
                        Assert.Equal(point, At(cue, 1400));
                        weapons.Accepted(point, Task.FromResult(false));
                    }
                }
                int start = second == true ? 1500 : 1100;
                Assert.Null(At(lit, start));
                var next = At(lit, start + 100);
                Assert.Null(weapons.SecondStageOffer);
                if (second == true)
                    Assert.Null(next);
                else
                {
                    Assert.Equal(point, next);
                    Assert.Equal(point, weapons.RetryOffer);
                }
            }
        }
    }

    [FrameFact("152-173317-904")]
    public void NeitherLitSlotCanStarveTheOtherDuringRepeatedUnspentPresses()
    {
        using var hud = Slot(Left, "152-173317-904");
        using var source = hud.SubMat(new Rect(310, 540, 140, 158));
        using var target = hud.SubMat(new Rect(830, 540, 140, 158));
        source.CopyTo(target);
        var weapons = Reader();
        long t = Qpc.Now;
        var casts = new List<ScreenPoint>();
        for (int ms = 0; ms <= 4100; ms += 100)
        {
            if (weapons.Observe(hud, null, t + Qpc.Milliseconds(ms), innerY: null,
                confirmCooldown: true) is not { } point) continue;
            casts.Add(point);
            weapons.Accepted(point, Task.FromResult(true));
        }
        Assert.Equal(new[] { Left, Right, Left, Right, Left }, casts);
    }

    private static Mat Slot(ScreenPoint point, string name)
    {
        using var sample = Read(name);
        var hud = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        using var source = sample.SubMat(new Rect(310, 540, 140, 158));
        using var destination = hud.SubMat(new Rect(point.X - 70, 540, 140, 158));
        source.CopyTo(destination);
        return hud;
    }

    private static string PathTo(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj")))
                return Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-19",
                    name.StartsWith("152-", StringComparison.Ordinal) ? $"race-152/weapon-{name[4..]}.png" :
                    $"weekend-185/race-weapon-{name}.png");
        return "";
    }

    private static Mat Read(string name)
    {
        using var bgr = Cv2.ImRead(PathTo(name));
        return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
    }

    private sealed class FrameFactAttribute : FactAttribute
    {
        public FrameFactAttribute(params string[] names)
        {
            if (names.Any(name => !File.Exists(PathTo(name))))
                Skip = "需要多人竞速武器实拍。";
        }
    }
}
