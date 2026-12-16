using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BattleKernelReplayTests
{
    [TrainingEvidence]
    public async Task RealGroundSkatesAndCoinBandKeepsFeetLowButRopeRevokesMovement()
    {
        using var ground = Frame("ground-coins");
        using var rope = Frame("rope");
        using var reader = new BountyBattleReader(Path.Combine(Root(), "assets"), readGroundCoins: true);
        using var kernel = new BattleKernel(Path.Combine(Root(), "assets"), trainingWeapons: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var stamp));
        var a = reader.Read(stamp, ground, chargeThroughoutBattle: true);
        Assert.Equal(BountyTerrain.Ground, a.Terrain);
        kernel.Decide(a, ground, touch);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Any(p => p == new ScreenPoint(190,620)), 700));
        Assert.True(touch.TryStamp(2, out stamp));
        var b = reader.Read(stamp, rope, chargeThroughoutBattle: true);
        Assert.True(b.OnRope);
        kernel.Decide(b, rope, touch);
        await Task.Delay(70);
        var count = device.Presses.Count(IsMovement);
        await Task.Delay(175);
        Assert.Equal(count, device.Presses.Count(IsMovement));

        static bool IsMovement(ScreenPoint p) => p.Y >= 600 && p.X is 190 or 1090;
    }

    [TrainingEvidence]
    public void SecondStageMustHaveItsOwnTimerAndBadge()
    {
        using var recast = Frame("weapon-second-ready");
        using var animated = Frame("weapon-second-ready-video");
        using var pre = Frame("weapon-countdown");
        using var cast = Frame("ihe-cast");
        var main = new ScreenPoint(380,628);
        Assert.True(HayabusaWeapons.HasSecondStageCue(recast, main));
        Assert.True(HayabusaWeapons.HasSecondStageCue(animated, main));
        Assert.False(HayabusaWeapons.HasSecondStageCue(pre, main));
        Assert.False(HayabusaWeapons.HasSecondStageCue(cast, main));
        Assert.False(HayabusaWeapons.HasSecondStageCue(recast, new(900,628)));

        using var withoutTimer = recast.Clone();
        using var timer = new Mat(withoutTimer, new Rect(333, 546, 86, 33));
        timer.SetTo(Scalar.Black);
        Assert.False(HayabusaWeapons.HasSecondStageCue(withoutTimer, main));
        using var noBadge = recast.Clone();
        using var badge = new Mat(noBadge,new Rect(401, 647, 24, 29));
        badge.SetTo(Scalar.Black);
        Assert.False(HayabusaWeapons.HasSecondStageCue(noBadge, main));
    }

    [TrainingEvidence]
    public void SecondStageRetriesAnUnchangedRealButtonAfterItsWindup()
    {
        using var waiting = Frame("weapon-countdown");
        using var cue = Frame("weapon-second-ready-video");
        var main = new ScreenPoint(380,628);
        var weapon = new HayabusaWeapons(allowSecondStage: true);
        long origin = Qpc.Now;
        ScreenPoint? At(int ms, Mat frame, ScreenPoint? first = null) =>
            weapon.Observe(frame, first, origin + Qpc.Milliseconds(ms), outerSlotsOnly: true);
        Assert.Equal(main, At(0, waiting, main));
        weapon.Accepted(main, Task.FromResult(true));
        Assert.Null(At(300, cue));
        Assert.Equal(main, At(700, cue));
        Assert.Equal(main, weapon.SecondStageOffer);
        weapon.Accepted(main, Task.FromResult(true));
        Assert.Null(At(970, cue));
        Assert.Equal(main, At(1210, cue));
        weapon.Accepted(main, Task.FromResult(true));
        Assert.Null(At(1400, waiting));
        Assert.Null(At(1530, waiting));
        Assert.Null(At(1900, cue));
    }

    [TrainingEvidence]
    public void AnExistingCueCannotTurnAFirstPressIntoASecondStage()
    {
        using var cue = Frame("weapon-second-ready-video");
        using var waiting = Frame("weapon-countdown");
        var main = new ScreenPoint(380, 628);
        var weapon = new HayabusaWeapons(allowSecondStage: true);
        long start = Qpc.Now;
        ScreenPoint? At(int ms, Mat frame, ScreenPoint? first = null) =>
            weapon.Observe(frame, first, start + Qpc.Milliseconds(ms), outerSlotsOnly: true);

        Assert.Equal(main, At(0, cue, main));
        weapon.Accepted(main, Task.FromResult(true));
        Assert.Null(At(250, cue, main));
        Assert.Null(At(700, cue, main));
        Assert.Null(At(850, waiting));
        Assert.Equal(main, At(1000, cue));
        Assert.Equal(main, weapon.SecondStageOffer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionBountyKeepsTheTenSecondCappedRewardDelay(bool capped)
    {
        using var combat = new BountyBattle();
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var skill = new ScreenPoint(55, 62);
        Assert.True(touch.TryStamp(1, out var f));
        long anchor = f.CapturedAt - Qpc.Milliseconds(10_000);
        combat.Update(new(f with { CapturedAt = capped ? anchor : f.CapturedAt }, BountyTerrain.Boss, skill),
            touch, rewardQuotaExhausted: capped);
        if (capped)
        {
            Assert.True(touch.TryStamp(2, out f));
            combat.Update(new(f with { CapturedAt = anchor + Qpc.Milliseconds(9_990) }, BountyTerrain.Boss, skill),
                touch, rewardQuotaExhausted: true);
            await Task.Delay(60);
            Assert.Empty(device.Presses);

            Assert.True(touch.TryStamp(3, out f));
            combat.Update(new(f with { CapturedAt = anchor + Qpc.Milliseconds(10_000) }, BountyTerrain.Boss, skill),
                touch, rewardQuotaExhausted: true);
        }
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 1, 650));
        Assert.Equal(skill, Assert.Single(device.Presses));
    }

    [TrainingEvidence]
    public Task ProductionBountySendsASecondStageOnlyForFreshMainWeaponCue() =>
        CheckBountyWeapon(380);

    [TrainingEvidence]
    public Task ProductionBountySendsASecondStageOnlyForFreshSubWeaponCue() =>
        CheckBountyWeapon(900);

    [Fact]
    public void DualReadyHudWaitsForMainRecastThenUsesTheRealOrangeSubWeaponCue()
    {
        var frames = Path.Combine(Root(), "tests/fixtures/evidence");
        var pair = Path.Combine(frames, "2026-12-16/sub-weapon");
        var right = Path.Combine(frames, "2026-12-14/snow-multi");
        if (!File.Exists(Path.Combine(pair, "102547739.png")) ||
            !File.Exists(Path.Combine(right, "right-weapon-first-ready.png"))) return;

        using var first = Cv2.ImRead(Path.Combine(right, "right-weapon-first-ready.png"));
        using var hud = first.CvtColor(ColorConversionCodes.BGR2RGBA);
        var main = new ScreenPoint(380, 628);
        var sub = new ScreenPoint(900, 628);
        var weapons = new HayabusaWeapons(allowSecondStage: true) { RetryUnspent = true };
        long start = Qpc.Now;

        // Real paired button crops on a visible boss HUD. Replay the short main
        // cue at the 650 ms threshold, then the recorded right-hand sequence.
        Assert.Equal(main, Observe(pair, "102547739", 0));
        weapons.Accepted(main, Task.FromResult(true));
        Assert.Null(Observe(pair, "102547936", 200));
        Assert.Equal(main, Observe(pair, "102548328", 650));
        Assert.Equal(main, weapons.SecondStageOffer);
        weapons.Accepted(main, Task.FromResult(true));
        Assert.Null(Observe(pair, "102548518", 850));
        Assert.Equal(main, weapons.CooldownConfirmed);
        Assert.Null(Observe(pair, "102549339", 1649));
        Assert.Equal(sub, Observe(pair, "102549539", 1650));
        Assert.Null(weapons.SecondStageOffer);
        weapons.Accepted(sub, Task.FromResult(true));
        Assert.Null(Observe(right, "right-weapon-orange-followup", 1950));
        Assert.Equal(sub, Observe(right, "right-weapon-orange-followup", 2300));
        Assert.Equal(sub, weapons.SecondStageOffer);
        Assert.Null(weapons.RetryOffer);
        weapons.Accepted(sub, Task.FromResult(true));
        Assert.Null(Observe(right, "right-weapon-cooling", 2500));
        Assert.Equal(sub, weapons.CooldownConfirmed);

        ScreenPoint? Observe(string directory, string name, int ms)
        {
            using var source = Cv2.ImRead(Path.Combine(directory, name + ".png"));
            using var rgba = source.CvtColor(ColorConversionCodes.BGR2RGBA);
            if (directory == pair)
            {
                using var leftIcon = rgba.SubMat(new Rect(0, 0, 160, 165));
                using var leftSlot = hud.SubMat(new Rect(300, 530, 160, 165));
                leftIcon.CopyTo(leftSlot);
            }
            using var icon = rgba.SubMat(directory == pair ? new Rect(160, 0, 160, 165) : new Rect(820, 530, 160, 165));
            using var slot = hud.SubMat(new Rect(820, 530, 160, 165));
            icon.CopyTo(slot);
            return weapons.Observe(hud, null, start + Qpc.Milliseconds(ms), innerY: null,
                confirmCooldown: true, singleReadyFrame: true);
        }
    }

    private static async Task CheckBountyWeapon(int x)
    {
        using var blank = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(5, 5, 5, 255));
        Cv2.Rectangle(blank, new Rect(450, 67, 350, 12), new Scalar(245, 18, 12, 255), -1);
        using var ready = blank.Clone();
        using var followUp = blank.Clone();
        using var actualCue = Frame("weapon-second-ready-video");
        var weapon = new ScreenPoint(x, 628);
        Cv2.Circle(ready, new Point(x, 628), 50, new Scalar(230, 230, 230, 255), thickness: 8);
        using (var from = new Mat(actualCue, new Rect(329, 543, 102, 137)))
        using (var to = new Mat(followUp, new Rect(x - 51, 543, 102, 137))) from.CopyTo(to);
        Assert.True(TeamBattleHud.Ready(ready, false, x == 380 ? 6 : 7) == weapon);
        Assert.True(HayabusaWeapons.HasSecondStageCue(followUp, weapon));

        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var combat = new BountyBattle();
        await touch.Initialized;
        long seq = 0;
        Send(ready, BountyTerrain.Rope);
        Send(ready, BountyTerrain.Rope);
        Assert.Empty(device.Presses);
        Send(ready, BountyTerrain.Boss);
        Send(ready, BountyTerrain.Boss);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 1, 650));
        Assert.Equal(weapon, Assert.Single(device.Presses));

        // A quiet but recognizable HUD must not trigger a second press.
        for (int i = 0; i < 8; i++)
        {
            Send(blank, BountyTerrain.Boss);
            await Task.Delay(100);
        }
        Assert.Single(device.Presses);

        Send(followUp, BountyTerrain.Boss);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 2, 650));
        Assert.Equal(new[] { weapon, weapon }, device.Presses.ToArray());
        Send(blank, BountyTerrain.Unconfirmed);
        // Even a delayed repeat of the final screen has no first-stage receipt.
        Send(followUp, BountyTerrain.Rope);
        await Task.Delay(190);
        Assert.Equal(2, device.Presses.Count);

        void Send(Mat rgba, BountyTerrain terrain)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            combat.Update(new(frame, terrain, null, terrain == BountyTerrain.Rope), touch, hud: rgba);
        }
    }

    [TrainingEvidence]
    public async Task OniAutoRunKeepsItsCardRowAndDoesNotCastDisabledWeapons()
    {
        using var frameImage = Frame("rope");
        Cv2.Rectangle(frameImage, new Rect(325, 563, 640, 157), new Scalar(6, 6, 6, 255), -1);
        var card = new ScreenPoint(522, 669);
        var link = new ScreenPoint(634, 669);
        var disabled = new ScreenPoint(900, 628);
        var bright = new Scalar(230, 230, 230, 255);
        foreach (var slot in new[] { card, link })
            Cv2.Circle(frameImage, new Point(slot.X, slot.Y), 43, bright, 5);
        Cv2.Circle(frameImage, new Point(disabled.X, disabled.Y), 50, bright, 8);
        Cv2.Line(frameImage, new Point(873, 655), new Point(927, 601), bright, 6);
        Assert.Equal(card, TeamBattleHud.Ready(frameImage, true, 0));
        Assert.Equal(link, TeamBattleHud.Ready(frameImage, true, 1));
        Assert.Null(TeamBattleHud.Ready(frameImage, true, 7));

        using var combat = new WeekendOniBattle(Path.Combine(Root(), "assets"));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        for (int i = 0; i < 30 && !device.Presses.Contains(link); i++)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            Assert.True(combat.Update(stamp, frameImage, touch));
            await Task.Delay(25);
        }

        Assert.Contains(card, device.Presses);
        Assert.Contains(link, device.Presses);
        Assert.DoesNotContain(disabled, device.Presses);
        Assert.DoesNotContain(device.Presses, point => point.X is 190 or 1090);

        Assert.True(touch.TryStamp(++seq, out var end));
        combat.Reset(end, touch);
        int presses = device.Presses.Count;
        await Task.Delay(120);
        Assert.Equal(presses, device.Presses.Count);
    }

    [TrainingEvidence]
    public async Task ReadyBeforeBossHonorsTheRuleAndDetachingRestoresBaseIntent()
    {
        using var before = Frame("full-before-boss");
        using var reader = new BountyBattleReader(Path.Combine(Root(), "assets"), readGroundCoins: true);
        using var kernel = new BattleKernel(Path.Combine(Root(), "assets"), trainingWeapons: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var fallback = new TimingTestRule();
        string? plugin = Environment.GetEnvironmentVariable("NINJA3_TRAINING_COMBAT_DLL");
        IBattleSceneRule rule = plugin is null ? fallback :
            BattleSceneModule.Open("training-combat", plugin, TrainingCombatRules.Create,
                SkillStart.AfterBossAppears, SkillStart.AsSoonAsReady);
        Assert.True(touch.TryStamp(1, out var stamp));
        var screen = reader.Read(stamp, before, chargeThroughoutBattle: true);
        Assert.Equal(BountyTerrain.Rope, screen.Terrain);
        Assert.NotNull(screen.Ninjutsu);
        kernel.ReplaceRule(rule, stamp, touch);
        Assert.True(touch.TryStamp(2, out stamp));
        kernel.Decide(screen with { Frame = stamp }, before, touch);
        await Task.Delay(80);
        Assert.Empty(device.Presses);
        Assert.True(touch.TryStamp(3, out stamp));
        kernel.ReplaceRule(null, stamp, touch);
        if (plugin is null)
            Assert.True(fallback.Disposed);
        else
            Assert.Equal(SkillStart.AsSoonAsReady,
                rule.Apply(screen, before, BattleIntent.FromHud(screen)).NinjutsuStart);
        Assert.True(touch.TryStamp(4, out stamp));
        kernel.Decide(screen with { Frame = stamp }, before, touch);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Any(p => p.X < 115 && p.Y > 200), 800));
    }

    [TrainingEvidence]
    public void SilverOwlUsesSharedButtonRecognitionWithFeathersMasked()
    {
        using var reader = new BattleNinjutsuReader(Path.Combine(Root(), "assets"));
        using var active = Frame("owl-185-follow-up");
        using var spent = Frame("owl-185-spent");
        using var masked = new Mat(active, new Rect(155, 255, 55, 165));
        masked.SetTo(Scalar.Black);
        var continuation = reader.ReadButtons(active, true, true);
        Assert.Null(continuation.Ready);
        Assert.Equal(new ScreenPoint(82,338), continuation.FollowUp);
        Assert.Null(reader.ReadButtons(spent, true, true).FollowUp);
    }
    [PepperEvidence]
    public void PepperFindsTheActuallyLitUpperChoiceAfterRealHudDrift()
    {
        using var character = new CharacterNinjutsu(Path.Combine(Root(), "assets"), new());
        using var absent = Frame("pepper-upper-real-missing");
        using var cooling = Frame("pepper-upper-real-cooling");
        using var rearmed = Frame("pepper-upper-real-rearmed");
        var previous = new ScreenPoint(174, 264);
        Assert.Null(character.LocateReadyPepperUpper(absent, previous));
        Assert.Null(character.LocateReadyPepperUpper(cooling, previous));
        Assert.Equal(new ScreenPoint(180, 258), character.LocateReadyPepperUpper(rearmed, previous));
    }

    private sealed class PepperEvidenceAttribute : FactAttribute
    {
        public PepperEvidenceAttribute()
        {
            if (Environment.GetEnvironmentVariable("NINJA3_REQUIRED_COMBAT_REPLAY") != "1" &&
                !new[] { "pepper-upper-real-missing", "pepper-upper-real-cooling", "pepper-upper-real-rearmed" }
                    .All(name => File.Exists(PathFor(name))))
                Skip = "缺少 185 双椒实拍素材。";
        }
    }

    [WeiliEvidence]
    public async Task WeiliRetainsItsCastThroughTheRealHudCutInAndContinuesOnlyOnVerifiedHud()
    {
        using var ready = Frame("weili-ready-boss");
        using var hidden = Frame("weili-cut-in");
        using var branch = Frame("weili-sword-visible");
        using var kernel = new BattleKernel(Path.Combine(Root(), "assets"), trainingWeapons: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;

        kernel.ReplaceRule(new TimingTestRule(), Stamp(), touch);
        var initial = Stamp();
        kernel.Decide(new(initial, BountyTerrain.Boss, new(82, 338), OnRope: true), ready, touch);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 1, 700));
        Assert.Equal(new ScreenPoint(82, 338), device.LastPoint);
        var cutIn = Stamp();
        kernel.Decide(new(cutIn, BountyTerrain.Unconfirmed, null), hidden, touch);
        await Task.Delay(200);
        Assert.Single(device.Presses);
        var visible = Stamp();
        kernel.Decide(new(visible, BountyTerrain.Boss, null, OnRope: true), branch, touch);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 2, 700));
        Assert.InRange(device.LastPoint.X, 205, 240);
        Assert.InRange(device.LastPoint.Y, 330, 372);

        FrameStamp Stamp()
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            return stamp;
        }
    }

    private sealed class WeiliEvidenceAttribute : FactAttribute
    {
        public WeiliEvidenceAttribute()
        {
            if (Environment.GetEnvironmentVariable("NINJA3_REQUIRED_COMBAT_REPLAY") != "1" &&
                !new[] { "weili-ready-boss", "weili-cut-in", "weili-sword-visible" }
                    .All(name => File.Exists(PathFor(name))))
                Skip = "缺少 185 卫鲤实拍素材。";
        }
    }

    [ZiyuanEvidence]
    public void SameButtonFollowUpReadsLitPurplePipsWithTheActualExpandedButton()
    {
        using var reader = new BattleNinjutsuReader(Path.Combine(Root(), "assets"));
        using var ready = Frame("ziyuan-before-boss");
        using var lit = Frame("ziyuan-lit-follow-up");
        using var spent = Frame("ziyuan-spent");
        Assert.Null(reader.ReadPurpleChain(ready));
        Assert.Null(reader.ReadPurpleChain(spent));
        var choice = reader.ReadButtons(lit, onRope: true, allowWhiteCharge: true);
        Assert.Null(choice.Ready);
        var target = Assert.IsType<ScreenPoint>(choice.FollowUp);
        Assert.InRange(target.X, 76, 90);
        Assert.InRange(target.Y, 332, 346);
        using var pips = new Mat(lit, new Rect(118, 309, 72, 121));
        pips.SetTo(Scalar.Black);
        Assert.Null(reader.ReadPurpleChain(lit));
    }

    private sealed class ZiyuanEvidenceAttribute : FactAttribute
    {
        public ZiyuanEvidenceAttribute()
        {
            if (Environment.GetEnvironmentVariable("NINJA3_REQUIRED_COMBAT_REPLAY") != "1" &&
                !new[] { "ziyuan-before-boss", "ziyuan-lit-follow-up", "ziyuan-spent" }
                    .All(name => File.Exists(PathFor(name))))
                Skip = "缺少 185 紫原实拍素材。";
        }
    }

    private sealed class TimingTestRule : IBattleSceneRule
    {
        public bool Disposed { get; private set; }

        public BattleIntent Apply(BountyBattleScreen screen, Mat rgba, BattleIntent baseline) =>
            baseline with { NinjutsuStart = SkillStart.AfterBossAppears, Weapons = false };

        public void Dispose() => Disposed = true;
    }

    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(d.FullName, "worker/Ninja3Worker.csproj")))
            d = d.Parent ?? throw new DirectoryNotFoundException();
        return d.FullName;
    }

    private static string PathFor(string name) =>
        Path.Combine(Root(), "tests/fixtures/evidence/2026-12-14/training185-combat", name + ".png");

    private static Mat Frame(string name)
    {
        string file = PathFor(name);
        Assert.True(File.Exists(file), "缺少 185 必须的实拍回放：" + file);
        using var im = Cv2.ImRead(file);
        Assert.Equal(1280, im.Width);
        Assert.Equal(720, im.Height);
        return im.CvtColor(ColorConversionCodes.BGR2RGBA);
    }

    private sealed class TrainingEvidenceAttribute : FactAttribute
    {
        public TrainingEvidenceAttribute()
        {
            if (Environment.GetEnvironmentVariable("NINJA3_REQUIRED_COMBAT_REPLAY") != "1" &&
                !new[] {"ground-coins", "rope", "weapon-second-ready", "weapon-second-ready-video", "weapon-countdown", "ihe-cast", "full-before-boss", "owl-185-follow-up", "owl-185-spent"}.All(name => File.Exists(PathFor(name))))
                Skip = "缺少本地 185 实拍素材。发布前须开启 NINJA3_REQUIRED_COMBAT_REPLAY=1 验证。";
        }
    }
}
