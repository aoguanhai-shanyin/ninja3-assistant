using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowBattleRecoveryTests
{
    private const string Frames = "tests/fixtures/warm-snow/boss-reversed-1812-";
    private const string Regular = "tests/fixtures/evidence/2026-12-10/season-update/third-guardian-rope-top.png";
    private const string Claimed = "tests/fixtures/evidence/2026-12-10/season-update/third-both-claimed.png";
    private const string Chest = "tests/fixtures/warm-snow/084423-0844-snow185-inprogress.png";

    [BossReplay]
    public void BothDirectionsAndSnowSkillsAreRequiredOnTheReversedRope()
    {
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), navigation: true, warmSnow: true);
        foreach (string suffix in new[] { "before", "trigger", "after" })
        {
            using var bgr = Cv2.ImRead(Path.Combine(Root!, Frames + suffix + ".png"));
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            var hud = reader.ReadWarmSnowBattle(rgba);
            Assert.True(hud is { OnRope: true, BelowRope: false, Guanri: true, SchoolReady: true }, suffix);
            Assert.InRange(hud.Value.Left.X, 180, 200);
            Assert.InRange(hud.Value.Right.X, 1075, 1100);
            Assert.Null(WarmSnowRopeDodge.KeepAboveTarget(hud));
            foreach (var hidden in new[] { new Rect(120, 555, 140, 150), new Rect(1010, 550, 160, 160),
                         new Rect(260, 480, 770, 95) })
            {
                using var partial = rgba.Clone();
                Cv2.Rectangle(partial, hidden, Scalar.Black, -1);
                Assert.Null(reader.ReadWarmSnowBattle(partial));
            }
        }
    }

    [BossReplay]
    public async Task ReversedBossFramesKeepCombatRateAndDispatchGuanriInOrder()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var snow = new WarmSnowDaily(Path.Combine(Root!, "assets"), _ => { }, exploreAfterDaily: true,
            clock: () => new DateTimeOffset(2026, 12, 15, 10, 12, 0, TimeSpan.Zero));
        long seq = 0;
        foreach (var suffix in new[] { "before", "trigger", "after" })
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Frames + suffix + ".png"));
            byte[] pixels = SimulationReplay.ToCapture(image);
            Assert.True(touch.TryStamp(++seq, out var stamp));
            snow.Recognize(stamp, pixels);
            Assert.Equal(CaptureContext.Combat, snow.CaptureMode);
            snow.Decide(stamp, touch);
            await Task.Delay(220);
        }
        Assert.Equal([new ScreenPoint(308, 535), new ScreenPoint(970, 535)],
            device.Presses.Where(p => p.Y == 535).ToArray());
        Assert.False(snow.Completion.IsCompleted);
    }

    [BossReplay]
    public async Task DodgeUsesTheVisibleDownArrowOnEachLayout()
    {
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), navigation: true, warmSnow: true);
        foreach (string path in new[] { Regular, Frames + "before.png" })
        {
            using var bgr = Cv2.ImRead(Path.Combine(Root!, path));
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            var hud = reader.ReadWarmSnowBattle(rgba);
            Assert.True(hud is { OnRope: true, BelowRope: false });
            // An isolated beam above the rope gives the two real layouts the same dodge cue.
            Cv2.Rectangle(rgba, new Rect(245, 140, 550, 425), new Scalar(65, 65, 85, 255), -1);
            Cv2.Rectangle(rgba, new Rect(250, 440, 530, 8), Scalar.Black, -1);
            Cv2.Rectangle(rgba, new Rect(310, 350, 120, 16), new Scalar(245, 205, 75, 255), -1);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            Assert.True(touch.TryStamp(1, out var stamp));
            var dodge = new WarmSnowRopeDodge();
            Assert.True(dodge.Update(new(stamp, GameScene.Battle), touch, rgba, hud.Value));
            Assert.True(device.Entered.Wait(1000));
            Assert.Equal(path == Regular ? hud.Value.Left : hud.Value.Right, device.LastPoint);
        }
    }

    [BossReplay]
    public async Task BattleReappearingAt89SecondsCancelsTheStaleExitButUnknownStillTimesOut()
    {
        var statuses = new List<string>();
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long origin = Qpc.Now, seq = 0;
        var unknown = new byte[FrameLoop.BufferSize];
        byte[] fight = Capture(Regular), chest = Capture(Chest);
        using var snow = new WarmSnowDaily(Path.Combine(Root!, "assets"), statuses.Add, exploreAfterDaily: true,
            clock: () => new DateTimeOffset(2026, 12, 15, 10, 12, 0, TimeSpan.Zero));
        Tick(Capture(Claimed), -2000);
        Assert.Contains(statuses, s => s.Contains("圣物 3/3（已领取），击杀 3/3（已领取）"));
        Tick(fight, 0);
        Tick(unknown, 4000);
        Tick(unknown, 69_500);
        Assert.False(snow.Completion.IsCompleted);
        Tick(fight, 89_000);
        Assert.Contains(statuses, s => s.Contains("重新确认本局进度（战斗）"));
        // The first room scan can consume the touch budget. A stale frame proves
        // progress but must not press anything. The next 1 Hz frame can open the chest.
        var openChest = new ScreenPoint(922, 453);
        Tick(chest, 102_000, ageMs: 201);
        Assert.False(snow.Completion.IsCompleted);
        Assert.Contains("雪落忍界：Chest", statuses);
        Assert.DoesNotContain(openChest, device.Presses);
        Tick(chest, 103_000);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Contains(openChest), 500),
            string.Join(" | ", statuses));
        Assert.DoesNotContain(device.Presses, p => p.X > 1200 && p.Y < 80);
        Tick(unknown, 106_000);
        Tick(unknown, 193_000);
        Assert.True(snow.Completion.IsFaulted);
        Assert.IsType<ActivityDeferredTodayException>(snow.Completion.Exception!.GetBaseException());

        void Tick(byte[] pixels, int elapsed, int ageMs = 0)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            stamp = stamp with { CapturedAt = stamp.CapturedAt - Qpc.Milliseconds(ageMs) };
            snow.Recognize(stamp, pixels);
            snow.Decide(stamp, touch, origin + Qpc.Milliseconds(elapsed));
        }

        static byte[] Capture(string file)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, file));
            return SimulationReplay.ToCapture(image);
        }
    }

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private sealed class BossReplayAttribute : FactAttribute
    {
        public BossReplayAttribute()
        {
            if (Root is not { } root || new[] { Frames + "before.png", Frames + "trigger.png", Frames + "after.png",
                Regular, Claimed, Chest, "assets/warm-snow/guanri-flight.png" }.Any(file => !File.Exists(Path.Combine(root, file))))
                Skip = "需要雪落忍界首领战、宝箱房实拍及识别资源。";
        }
    }
}
