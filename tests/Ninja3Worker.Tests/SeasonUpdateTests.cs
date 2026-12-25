using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class SeasonUpdateTests
{
    [Fact]
    public void SnowBudgetAllowsLastRewardReadBeforeReturningButNeverStartsAnotherRound()
    {
        var tasks = new ScreenPoint(1097, 64);
        var exit = new ScreenPoint(78, 63);
        var solo = new ScreenPoint(410, 338);
        var page = new WarmSnowDailyPage(WarmSnowPanel.Landing, tasks, exit);
        Assert.Equal(tasks, WarmSnowReturnFlow.LandingAction(page, true, false, false, true, true, solo));
        Assert.Equal(exit, WarmSnowReturnFlow.LandingAction(page, false, false, false, true, true, solo));
        Assert.Equal(exit, WarmSnowReturnFlow.LandingAction(page, true, false, true, true, true, solo));
        Assert.Equal(exit, WarmSnowReturnFlow.LandingAction(page, true, false, false, true, false, solo));
        Assert.Equal(solo, WarmSnowReturnFlow.LandingAction(page, false, false, false, false, true, solo));
    }

    [Fact]
    public void OldCampaignReceiptDoesNotSkipNewSignInOnSameGameDay()
    {
        var temp = Directory.CreateTempSubdirectory("ninja-season-receipt-");
        try
        {
            var tracker = new DailyProgress(temp.FullName, 1, temp.FullName);
            var day = new DateOnly(2026, 12, 10);
            tracker.ConfirmMonthlySignIns(day, 10);
            var monthly = Assert.Single(temp.GetFiles("*.json"));
            string old = Path.ChangeExtension(monthly.FullName, "limited.json");
            File.WriteAllText(old, """{"version":1,"day":"2026-12-10","monthlySignIns":1}""");
            File.Copy(old, Path.ChangeExtension(monthly.FullName, "limited-20261210-bloodshadow.json"));
            Assert.False(tracker.ReadLimitedSignIn(day));
            tracker.ConfirmLimitedSignIn(day);
            Assert.True(tracker.ReadLimitedSignIn(day));
            Assert.False(tracker.ReadLimitedSignIn(day.AddDays(1)));
            Assert.Equal(10, tracker.ReadMonthlySignIns(day));
            Assert.True(File.Exists(old));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void WarmSnowOnlyAcknowledgesItsOwnClaimAndWaitsForTheRowAfterReward()
    {
        var flow = new WarmSnowClaimFlow();
        long now = Qpc.Now;
        var reward = new WarmSnowDailyPage(WarmSnowPanel.Reward, Close: new(640, 645));
        var before = new WarmSnowDailyPage(WarmSnowPanel.DailyTasks, ClaimRelics: new(988, 207));
        var after = new WarmSnowDailyPage(WarmSnowPanel.DailyTasks, RelicsClaimed: true);
        Assert.Equal(WarmSnowClaimAction.None, flow.Decide(reward, now).Action);
        Assert.Equal(WarmSnowClaimAction.ClaimRelics, flow.Decide(before, now).Action);
        flow.ConfirmDispatch(WarmSnowClaimAction.ClaimRelics, now);
        Assert.Equal(WarmSnowClaimAction.None, flow.Decide(before, now).Action);
        Assert.Equal(WarmSnowClaimAction.ConfirmReward, flow.Decide(reward, now).Action);
        flow.ConfirmDispatch(WarmSnowClaimAction.ConfirmReward, now);
        Assert.True(flow.AwaitingReward);
        Assert.Equal(WarmSnowClaimAction.None, flow.Decide(reward, now).Action);
        Assert.Equal(WarmSnowClaimAction.None, flow.Decide(after, now).Action);
        Assert.False(flow.AwaitingReward);
    }

    [LiveSeasonFrames]
    [InlineData("event-home-185", "Home", null, null)]
    [InlineData("event-lobby-185", "Hall", null, null)]
    [InlineData("event-main-185", "Landing", null, null)]
    [InlineData("event-tasks-185", "DailyTasks", 0, 0)]
    [InlineData("event-tasks-after-solo-185", "DailyTasks", 1, 0)]
    [InlineData("second-tasks-claimable", "DailyTasks", 3, 0)]
    [InlineData("second-tasks-claimed", "DailyTasks", 3, 0)]
    [InlineData("third-after-win-tasks", "DailyTasks", 3, 1)]
    [InlineData("third-three-tasks", "DailyTasks", 3, 3)]
    [InlineData("third-both-claimed", "DailyTasks", 3, 3)]
    [InlineData("third-kill-reward", "Reward", null, null)]
    [InlineData("second-task-reward", "Reward", null, null)]
    [InlineData("event-multiplayer-185", "Unknown", null, null)]
    [InlineData("event-fight-check-185", "Unknown", null, null)]
    public void OnlyRecognizesWarmSnowDailyAndItsOwnProgress(string name, string panel, int? relics, int? monsters)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        using var rgba = new Mat();
        Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), navigation: true, warmSnow: true);
        var page = reader.ReadWarmSnowDaily(rgba);
        Assert.Equal(panel, page.Panel.ToString());
        Assert.Equal(relics, page.Relics);
        Assert.Equal(monsters, page.Monsters);
        if (page.Panel == WarmSnowPanel.DailyTasks)
        {
            Assert.Null(page.Next);
            Assert.NotNull(page.Close);
            Assert.Equal(name == "second-tasks-claimable", page.ClaimRelics.HasValue);
            Assert.Equal(name is "second-tasks-claimed" or "third-after-win-tasks" or "third-three-tasks" or "third-both-claimed", page.RelicsClaimed);
            Assert.Equal(name == "third-three-tasks", page.ClaimMonsters.HasValue);
            Assert.Equal(name == "third-both-claimed", page.MonstersClaimed);
        }
        else if (page.Panel == WarmSnowPanel.Reward) Assert.NotNull(page.Close);
        else if (page.Panel != WarmSnowPanel.Unknown) Assert.NotNull(page.Next);
    }

    [LiveSeasonFrames]
    [InlineData("second-fight-hud", false)]
    [InlineData("185-silver-school-cooldown", true)]
    [InlineData("185-soul-vessel-before", null)]
    [InlineData("second-active-result", true)]
    [InlineData("third-guardian-rope-top", true)]
    [InlineData("second-battle-latest", null)]
    [InlineData("second-task-reward", null)]
    [InlineData("event-multiplayer-185", null)]
    public void WarmSnowUsesDifferentControlPairsOnGroundAndRope(string name, bool? onRope)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        using var rgba = new Mat();
        Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), navigation: true, warmSnow: true);
        Assert.Equal(onRope, reader.ReadWarmSnowBattle(rgba)?.OnRope);
    }

    [LiveSeasonFrames]
    [InlineData("second-battle-latest", (int)WarmSnowPanel.RunResults, 640, 669)]
    [InlineData("second-talents", (int)WarmSnowPanel.Talents, 787, 669)]
    [InlineData("second-exit-choice", (int)WarmSnowPanel.RunExitMenu, 640, 415)]
    [InlineData("second-fight-hud", (int)WarmSnowPanel.Unknown, 0, 0)]
    [InlineData("event-multiplayer-185", (int)WarmSnowPanel.Unknown, 0, 0)]
    [InlineData("second-tasks-claimable", (int)WarmSnowPanel.DailyTasks, 0, 0)]
    public void RecoveryOnlyOffersAnObservedNonDestructiveExit(string name, int panel, int x, int y)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        using var rgba = new Mat();
        Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), navigation: true, warmSnow: true);
        var page = reader.ReadWarmSnowDaily(rgba);
        Assert.Equal(panel, (int)page.Panel);
        var exit = WarmSnowReturnFlow.FindReturn(page);
        if (x == 0) { Assert.Null(exit); return; }
        Assert.InRange(exit!.Value.X, x - 7, x + 7);
        Assert.InRange(exit.Value.Y, y - 7, y + 7);
    }

    [LiveSeasonFrames]
    [InlineData("185-silver-gold-ready", true, false)]
    // The expanded owl's full white ring is a primary, even without follow-up runes.
    [InlineData("185-silver-white-no-runes", true, false)]
    [InlineData("185-silver-lit-runes", false, true)]
    [InlineData("185-silver-charging", false, false)]
    public void SnowUsesSharedFullGaugeAndRuneEvidence(string name, bool cast, bool followUp)
    {
        string assets = Path.Combine(Root!, "assets");
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(assets, warmSnow: true);
        using var combat = new WarmSnowCombat(assets);
        var controls = reader.ReadWarmSnowBattle(rgba);
        Assert.NotNull(controls);
        var buttons = combat.Read(rgba, controls.Value);
        Assert.Equal(cast, buttons.Ready.HasValue);
        Assert.Equal(followUp, buttons.FollowUp.HasValue);
        if (buttons.Ready is { } ready)
        {
            Assert.InRange(ready.X, 72, 94);
            Assert.InRange(ready.Y, 325, 351);
            Assert.Equal(NinjutsuGauge.FindFull(rgba, includePortrait: false), buttons.Ready);
        }
    }

    [LiveSeasonFrames]
    [InlineData("third-ninjutsu-ready", true)]
    [InlineData("third-ninjutsu-early", false)]
    [InlineData("third-ninjutsu-chain", false)]
    public void SharedSkillReaderFindsTheRelocatedReadyButton(string name, bool ready)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), warmSnow: true);
        using var combat = new WarmSnowCombat(Path.Combine(Root!, "assets"));
        var controls = reader.ReadWarmSnowBattle(rgba);
        var button = controls is { } active ? combat.Read(rgba, active).Ready : null;
        if (!ready) { Assert.Null(button); return; }
        Assert.NotNull(button);
        Assert.Equal(new ScreenPoint(85, 339), button.Value);
    }

    [LiveSeasonFrames]
    [InlineData("185-silver-gold-ready")]
    [InlineData("185-silver-white-no-runes")]
    [InlineData("third-ninjutsu-ready")]
    public async Task SnowUsesSharedFreshFrameDispatchAndDoesNotRepeatTheSameReadyGauge(string name)
    {
        string assets = Path.Combine(Root!, "assets");
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(assets, warmSnow: true);
        using var combat = new WarmSnowCombat(assets);
        var controls = reader.ReadWarmSnowBattle(rgba);
        Assert.NotNull(controls);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var first));
        combat.Decide(new GameScreen(first, GameScene.Unknown), touch, rgba, controls.Value);
        Assert.True(device.Entered.Wait(1000));
        Assert.InRange(device.LastPoint.X, 72, 96);
        Assert.InRange(device.LastPoint.Y, 315, 348);
        await Task.Delay(310);
        Assert.True(touch.TryStamp(2, out var next));
        combat.Decide(new GameScreen(next, GameScene.Unknown), touch, rgba, controls.Value);
        await Task.Delay(75);
        Assert.Single(device.Presses, point => point.X < 145);
        combat.Stop(next, touch);
    }

    [LiveSeasonFrames]
    [InlineData("third-ninjutsu-ready", (int)WarmSnowRopeDodge.Threat.Beam)]
    [InlineData("event-fight-check-185", (int)WarmSnowRopeDodge.Threat.Projectile)]
    [InlineData("185-boss-intro-warning", (int)WarmSnowRopeDodge.Threat.None)]
    [InlineData("third-ninjutsu-early", (int)WarmSnowRopeDodge.Threat.None)]
    [InlineData("second-fight-hud", (int)WarmSnowRopeDodge.Threat.None)]
    public void WarmSnowRopeDodgeDistinguishesActiveAttackFromCalmHud(string name, int threat)
    {
        string assets = Path.Combine(Root!, "assets");
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(assets, warmSnow: true);
        var controls = reader.ReadWarmSnowBattle(rgba);
        Assert.NotNull(controls);
        Assert.Equal(threat, (int)WarmSnowRopeDodge.Read(rgba, controls.Value));
    }

    [Fact]
    public void WarmSnowRopeDodgeDoesNotTreatTintAndWhiteTitleAsProjectiles()
    {
        using var rgba = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(112, 28, 22, 255));
        Cv2.Line(rgba, new(480, 485), new(776, 485), Scalar.Black, 3);
        Cv2.Rectangle(rgba, new Rect(290, 352, 130, 64), new Scalar(240, 82, 71, 255), -1);
        Cv2.Rectangle(rgba, new Rect(330, 367, 40, 30), new Scalar(255, 255, 255, 255), -1);
        Assert.Equal(WarmSnowRopeDodge.Threat.None,
            WarmSnowRopeDodge.Read(rgba, new(true, new(190, 630), new(1090, 630), new(970, 530))));
    }

    [Fact]
    public async Task WarmSnowRopeDodgeMovesAwayFromAttackAndDoesNotFlipIntoTheOtherBeam()
    {
        using var rgba = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(64, 80, 120, 255));
        Cv2.Line(rgba, new(480, 440), new(776, 440), Scalar.Black, 3);
        Cv2.Rectangle(rgba, new Rect(310, 500, 120, 16), new Scalar(245, 205, 75, 255), -1);
        var below = new WarmSnowBattleControls(true, new(190, 630), new(1090, 630), new(970, 530), true);
        var above = below with { BelowRope = false };
        Assert.Equal(WarmSnowRopeDodge.Threat.Beam, WarmSnowRopeDodge.Read(rgba, below));
        Assert.Equal(WarmSnowRopeDodge.Threat.None, WarmSnowRopeDodge.Read(rgba, above));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var dodge = new WarmSnowRopeDodge();
        Assert.True(touch.TryStamp(1, out var first));
        Assert.True(dodge.Update(new GameScreen(first, GameScene.Battle), touch, rgba, below));
        Assert.True(device.Entered.Wait(1000));
        Assert.Equal(below.Right, device.LastPoint);
        Assert.True(touch.TryStamp(2, out var next));
        Assert.True(dodge.Update(new GameScreen(next, GameScene.Battle), touch, rgba, below));
        Assert.Equal(1, device.DownCount);
        dodge.Stop(next, touch);
        Cv2.Rectangle(rgba, new Rect(310, 350, 120, 16), new Scalar(245, 205, 75, 255), -1);
        Assert.Equal(WarmSnowRopeDodge.Threat.None, WarmSnowRopeDodge.Read(rgba, below));
        Assert.Equal(WarmSnowRopeDodge.Threat.None, WarmSnowRopeDodge.Read(rgba, above));
    }

    [Fact]
    public async Task WarmSnowMultiplayerStaysAboveAndOnlyCorrectsConfirmedBelow()
    {
        var above = new WarmSnowBattleControls(true, new(190, 630), new(1090, 630), new(970, 530));
        var below = above with { BelowRope = true };
        var dodge = new WarmSnowRopeDodge();
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var first));
        var current = new GameScreen(first, GameScene.Battle);
        Assert.False(dodge.KeepAbove(current, touch, above));
        Assert.False(dodge.KeepAbove(current, touch, below with { OnRope = false }));
        Assert.Equal(0, device.DownCount);
        Assert.True(dodge.KeepAbove(current, touch, below));
        Assert.True(device.Entered.Wait(1000));
        Assert.Equal(below.Right, device.LastPoint);
        Assert.True(touch.TryStamp(2, out var next));
        Assert.False(dodge.KeepAbove(new GameScreen(next, GameScene.Battle), touch, below));
        Assert.Equal(1, device.DownCount);
    }

    [LiveSeasonFrames]
    [InlineData("185-retained-merchant", "Portal")]
    [InlineData("185-chapter-boss-confirm", "BossConfirm")]
    [InlineData("185-overlapping-portal-crest", "Portal")]
    [InlineData("third-schoolwalk3", "StatueApproach")]
    [InlineData("152-temple-far", "StatueApproach")]
    [InlineData("second-seven", "Statue")]
    [InlineData("second-seven-selection", "ChooseSchool")]
    [InlineData("second-seven-confirm", "ConfirmSchool")]
    [InlineData("third-schoolconfirm", "SchoolSelected")]
    [InlineData("third-schoolclose", "TempleExit")]
    [InlineData("third-snowroom", "Chest")]
    [InlineData("185-soul-vessel-before", "Chest")]
    [InlineData("185-soul-vessel-after", "Portal")]
    [InlineData("third-guardian-door", "Portal")]
    [InlineData("third-postbook", "BookSelect")]
    [InlineData("third-path-book", "SkipLoot")]
    [InlineData("third-after-win-equipment", "Gear")]
    [InlineData("152-gear-selected", "Equip")]
    public void SoloRunRecognizesItsProgressionStages(string name, string stage)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), warmSnow: true);
        var run = reader.ReadWarmSnowRun(rgba, 3, 0, false);
        Assert.Equal(stage, run.Stage.ToString());
        Assert.NotNull(run.Point);
    }

    [LiveSeasonFrames]
    [InlineData("185-soul-vessel-before", "185-soul-vessel-after")]
    public void SoulVesselNeedsSafeRoomAnchorsAndUsesItsTrackedPosition(string before, string after)
    {
        string assets = Path.Combine(Root!, "assets");
        using var emptyAnchor = Cv2.ImRead(Path.Combine(Root!, Folder, before + ".png"));
        using var withoutContainer = Cv2.ImRead(Path.Combine(Root!, Folder, after + ".png"));
        using var reader = new GameScreenReader(assets, warmSnow: true);
        using var rgba = emptyAnchor.CvtColor(ColorConversionCodes.BGR2RGBA);
        var room = reader.ReadWarmSnowRun(rgba, 3, 1, false);
        Assert.Equal(WarmSnowRunStage.Chest, room.Stage);
        Assert.InRange(room.Point!.Value.X, 910, 935);
        Assert.InRange(room.Point.Value.Y, 438, 470);

        // If the same object is visible under a non-room overlay, never act.
        Cv2.Rectangle(rgba, new Rect(113, 71, 171, 46), Scalar.Black, -1);
        Assert.Equal(WarmSnowRunStage.Unknown, reader.ReadWarmSnowRun(rgba, 3, 1, false).Stage);

        Cv2.CvtColor(withoutContainer, rgba, ColorConversionCodes.BGR2RGBA);
        Assert.Equal(WarmSnowRunStage.Portal, reader.ReadWarmSnowRun(rgba, 3, 1, false).Stage);
    }


    [LocalLimited152Replay]
    public async Task LimitedSignInUsesTheOtherFooterSlotButNeverGuessesWhenCovered()
    {
        string assets = Path.Combine(Root!, "assets");
        using var bgr = Cv2.ImRead(Path.Combine(Root!, ShiftedSignInFrame));
        using var reader = new GameScreenReader(assets, limited: true);
        var stamp = new FrameStamp(1, 1, Qpc.Now);
        var summon = reader.ReadBgr(stamp, bgr);
        Assert.Equal(GameScene.Summon, summon.Scene);
        Assert.Null(reader.Match("daily-cleanup/winter-signin-entry", new Rect(205, 605, 120, 94)));
        Assert.InRange(summon.LimitedSignIn!.Value.X, 150, 190);
        byte[] visible = SimulationReplay.ToCapture(bgr);
        using var covered = bgr.Clone();
        Cv2.Rectangle(covered, new Rect(120, 605, 120, 94), Scalar.Black, -1);
        byte[] hidden = SimulationReplay.ToCapture(covered);
        using var activity = new LimitedSignIn(assets, () => false);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        Tick(hidden);
        Tick(hidden);
        Assert.False(device.Entered.Wait(150));
        Tick(visible);
        Assert.True(device.Entered.Wait(500));
        Assert.InRange(device.LastPoint.X, 150, 190);
        Assert.InRange(device.LastPoint.Y, 630, 675);
        Assert.False(activity.Completion.IsCompleted);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var current));
            activity.Recognize(current, pixels);
            activity.Decide(current, touch);
        }
    }

    private const string ShiftedSignInFrame = "tests/fixtures/evidence/2026-12-11/limited-152/summon-two-controls.png";

    private sealed class LocalLimited152ReplayAttribute : FactAttribute
    {
        public LocalLimited152ReplayAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, ShiftedSignInFrame)))
                Skip = "需要本地 152 召唤页实拍。";
        }
    }

    private const string Folder = "tests/fixtures/evidence/2026-12-10/season-update";
    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker", "Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LiveSeasonFramesAttribute : TheoryAttribute
    {
        public LiveSeasonFramesAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Folder, "event-tasks-after-solo-185.png")))
                Skip = "需要本地雪落忍界实机回放。";
        }
    }
}
