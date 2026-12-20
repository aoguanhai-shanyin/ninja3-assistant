using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace Ninja3Worker;

public sealed class AdaptiveNavigationTests(ITestOutputHelper output)
{
    [Fact]
    public void OnlyTwoNewDestinationFramesAfterAPositivePressShortenTheWait()
    {
        var wait = new VerifiedPageWait<GameScene>();
        var receipt = new TaskCompletionSource<bool>();
        var submitted = new FrameStamp(1, 3, Qpc.Now);
        wait.Begin(submitted, GameScene.Mailbox, receipt.Task, 65);
        var next = new FrameStamp(2, 3, Qpc.Now + Qpc.Milliseconds(120));
        Assert.False(wait.Confirm(next, GameScene.Mailbox));
        receipt.SetResult(true);
        Assert.False(wait.Confirm(submitted, GameScene.Mailbox));
        Assert.False(wait.Confirm(next, GameScene.Mailbox));
        Assert.False(wait.Confirm(next, GameScene.Mailbox));
        Assert.False(wait.Confirm(Advance(), GameScene.Unknown));
        Assert.False(wait.Confirm(Advance(), GameScene.Mailbox));
        Assert.False(wait.Confirm(Advance(), GameScene.ShopPurchase));
        Assert.False(wait.Confirm(Advance(), GameScene.Mailbox));
        Assert.True(wait.Confirm(Advance(), GameScene.Mailbox));
        Assert.False(wait.Active);
        Assert.False(wait.Confirm(Advance(), GameScene.Mailbox));

        wait.Begin(submitted, GameScene.Mailbox, Task.FromResult(false), 65);
        Assert.False(wait.Confirm(Advance(), GameScene.Mailbox));
        Assert.False(wait.Confirm(Advance(), GameScene.Mailbox));
        wait.Begin(submitted, GameScene.Mailbox, Task.FromResult(true), 65);
        Assert.False(wait.Confirm(Advance(), GameScene.Mailbox));
        Assert.False(wait.Confirm(Advance() with { Generation = 4 }, GameScene.Mailbox));
        Assert.False(wait.Active);

        FrameStamp Advance() => next = new(next.Sequence + 1, 3, next.CapturedAt + Qpc.Milliseconds(25));
    }

    [Fact]
    public void AmbiguousScreensAndOneShotConfirmationsAreNeverRetried()
    {
        foreach (GameScene scene in new[] { GameScene.Unknown, GameScene.Battle, GameScene.Login, GameScene.ShopPurchase,
            GameScene.Reward, GameScene.Settlement, GameScene.BountyLeaveRoom, GameScene.TeamRoom, GameScene.ClientUpdate })
            Assert.False(TaskMenuNavigation.CanRetryReturn(scene));
        Assert.True(TaskMenuNavigation.CanRetryReturn(GameScene.RankTasks));
    }

    private const string Rank = "tests/fixtures/evidence/2026-12-09/rank-exit-152/live-101329.png";
    private const string Home = "tests/fixtures/evidence/2026-12-09/bounty-invite-152/lobby-1.png";
    private const string Tasks = "tests/fixtures/evidence/2026-12-10/season-update/event-tasks-185.png";
    private const string Landing = "tests/fixtures/evidence/2026-12-10/season-update/event-main-185.png";
    private const string MailIncident = "tests/fixtures/evidence/2026-12-20/bounty-152/";
    private const string SlowHome = MailIncident + "081609-966.png";
    private const string Treasure = MailIncident + "081620-154.png";
    private const string TreasureHeld = MailIncident + "081647-326.png";
    private const string TreasureOpening = MailIncident + "081613-356.png";
    private const string AbyssIncident = "tests/fixtures/evidence/2026-12-20/abyss-185/";
    private const string AbyssLoading = AbyssIncident + "082200-black.png";
    private const string AbyssBattle = AbyssIncident + "082200-fight.png";
    private const string AbyssRelay = AbyssIncident + "082232-relay.png";
    private const string AbyssResult = AbyssIncident + "082330-result.png";

    [LocalReplay(AbyssLoading, "assets/abyss/result-continue.png")]
    public async Task OldPreparationScreenAfterChallengeDoesNotReopenRewardsOrLoseCombatCapture()
    {
        using var preparation = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC3, Scalar.Black);
        var gold = new Scalar(20, 160, 240);
        Cv2.Rectangle(preparation, new Rect(180, 700, 35, 16), gold, -1);
        using var rewards = preparation.Clone();
        Cv2.Rectangle(preparation, new Rect(130, 487, 1052, 4), gold, -1);
        Cv2.Rectangle(rewards, new Rect(511, 207, 59, 5), new Scalar(104, 73, 88), -1);
        foreach (int y in new[] { 363, 493 })
            Cv2.Rectangle(rewards, new Rect(511, y, 59, 5), new Scalar(199, 149, 165), -1);
        Cv2.Rectangle(rewards, new Rect(957, 180, 52, 39), Scalar.White, -1);
        foreach (int y in AbyssScreen.RewardRows)
            Cv2.Rectangle(rewards, new Rect(873, y - 12, 98, 24), Scalar.White, -1);
        var pending = SimulationReplay.ToCapture(rewards);
        var menu = SimulationReplay.ToCapture(preparation);
        var loading = Capture(AbyssLoading);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var flow = new AbyssPreparation(Assets, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        await Press(pending, new(984, 201));
        await Press(menu, new(1067, 444));
        await Task.Delay(1300);
        Tick(menu);
        Assert.Equal(CaptureContext.Combat, flow.CaptureMode);
        Tick(loading);
        Tick(loading);
        Assert.Equal(2, device.DownCount);
        Assert.Equal(0, ocr.Submissions);
        Assert.False(flow.Completion.IsCompleted);

        async Task Press(byte[] pixels, ScreenPoint expected)
        {
            device.Entered.Reset();
            long end = Qpc.Now + Qpc.Milliseconds(2500);
            while (Qpc.Now < end && !device.Entered.IsSet)
            {
                Tick(pixels);
                await Task.Delay(30);
            }
            Assert.True(device.Entered.IsSet);
            Assert.Equal(expected, device.LastPoint);
        }

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            flow.Recognize(stamp, pixels);
            flow.Decide(stamp, touch);
        }
    }

    [LocalReplay(AbyssLoading, AbyssBattle, AbyssRelay, AbyssResult, "assets/abyss/result-continue.png")]
    public async Task AbyssRecoveryConfirmsOnlyTheVerifiedResultAndDoesNotRetryIt()
    {
        using var nav = new TaskMenuNavigation(Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        foreach (string path in new[] { AbyssLoading, AbyssBattle, AbyssRelay })
        {
            var pixels = Capture(path);
            Tick(pixels);
            Tick(pixels);
        }
        foreach (var area in new[] { new Rect(80, 534, 1120, 3), new Rect(270, 253, 730, 274), new Rect(511, 607, 260, 55) })
        {
            using var masked = Cv2.ImRead(Path.Combine(Root!, AbyssResult));
            Cv2.Rectangle(masked, area, area.Y == 253 ? Scalar.White : Scalar.Black, -1);
            var pixels = SimulationReplay.ToCapture(masked);
            Tick(pixels);
            Tick(pixels);
        }
        var result = Capture(AbyssResult);
        Tick(result);
        Assert.Empty(device.Presses);
        Tick(result);
        Assert.True(device.Entered.Wait(500), nav.ReturnDiagnostic);
        Assert.Equal(new ScreenPoint(640, 634), Assert.Single(device.Presses));
        await Task.Delay(800);
        Tick(result);
        Tick(result);
        Assert.Single(device.Presses);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            nav.Recognize(stamp, pixels);
            Assert.True(nav.ReturnToHome(stamp, touch));
        }
    }

    [LocalReplay(SlowHome, "assets/daily-cleanup/mail-title.png", "assets/daily-cleanup/mail-bulk.png")]
    public async Task SlowMailboxDoesNotReopenOrClaimOnATransientInbox()
    {
        using var inbox = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC3, Scalar.Black);
        Stamp("title", 584, 65);
        Stamp("bulk", 270, 612);
        Cv2.Rectangle(inbox, new Rect(1151, 74, 37, 36), Scalar.White, -1);
        inbox.Set(650, 1172, new Vec3b(140, 110, 85));
        byte[] home = Capture(SlowHome), mail = SimulationReplay.ToCapture(inbox);
        using var mailbox = new MailboxRewards(Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        Tick(home);
        Assert.True(device.Entered.Wait(500));
        device.Entered.Reset();
        await Task.Delay(850);
        Tick(home);
        Tick(mail);
        Tick(home);
        Tick(mail);
        Assert.Equal(CaptureContext.Responsive, mailbox.CaptureMode);
        Assert.Equal(new ScreenPoint(1145, 42), Assert.Single(device.Presses));
        Tick(mail);
        Assert.True(device.Entered.Wait(500));
        Assert.Equal([new ScreenPoint(1145, 42), new ScreenPoint(324, 629)], device.Presses.ToArray());
        Assert.False(mailbox.Completion.IsCompleted);

        void Stamp(string name, int x, int y)
        {
            using var patch = Cv2.ImRead(Path.Combine(Assets, $"daily-cleanup/mail-{name}.png"));
            using var target = new Mat(inbox, new Rect(x, y, patch.Width, patch.Height));
            patch.CopyTo(target);
        }

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            mailbox.Recognize(stamp, pixels);
            mailbox.Decide(stamp, touch);
        }
    }

    [LocalReplay(SlowHome, Treasure, TreasureHeld, TreasureOpening, "assets/daily-cleanup/nav-quiz-back.png")]
    public async Task OnlyVerifiedTreasureInventoryReturnsHomeAfterASecondFrame()
    {
        using var nav = new TaskMenuNavigation(Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        var inventory = Capture(Treasure);
        var held = Capture(TreasureHeld);
        var opening = Capture(TreasureOpening);
        Assert.True(Tick(opening));
        Assert.True(Tick(opening));
        foreach (var area in new[] { new Rect(12, 4, 94, 88), new Rect(114, 10, 195, 85),
            new Rect(782, 135, 489, 44), new Rect(814, 634, 192, 60), new Rect(1048, 634, 192, 60) })
        {
            using var masked = Cv2.ImRead(Path.Combine(Root!, Treasure));
            Cv2.Rectangle(masked, area, Scalar.Black, -1);
            byte[] incomplete = SimulationReplay.ToCapture(masked);
            Assert.True(Tick(incomplete));
            Assert.True(Tick(incomplete));
        }
        Assert.True(Tick(inventory, TaskMenuDestination.Mailbox));
        Assert.True(Tick(held, TaskMenuDestination.Mailbox));
        Assert.True(Tick(inventory));
        Assert.Empty(device.Presses);
        Assert.True(Tick(held));
        Assert.True(device.Entered.Wait(500), nav.ReturnDiagnostic);
        var button = Assert.Single(device.Presses);
        Assert.InRange(button.X, 60, 72);
        Assert.InRange(button.Y, 40, 50);
        await Task.Delay(100);
        Assert.False(Tick(Capture(SlowHome)));

        bool Tick(byte[] pixels, TaskMenuDestination destination = TaskMenuDestination.Home)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            nav.Recognize(stamp, pixels);
            return nav.ReturnToHome(stamp, touch, destination);
        }
    }

    [LocalReplay(Home, "assets/daily-cleanup/mail-title.png", "assets/daily-cleanup/mail-empty.png")]
    public async Task DefaultOneFpsMailboxSwitchesTemporarilyAndVerifiesTheEmptyInbox()
    {
        // Synthetic inbox contains only the local title, empty-state and close
        // controls. The replay device changes page only when the finger lifts.
        using var inbox = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC3, Scalar.Black);
        Stamp("title", 584, 65);
        Stamp("empty", 110, 380);
        Cv2.Rectangle(inbox, new Rect(1151, 74, 37, 36), Scalar.White, -1);
        inbox.Set(650, 1172, new Vec3b(140, 110, 85));
        byte[] home = Capture(Home);
        var device = new ReplayDevice([new(Home, 1145, 42), new("empty inbox", 1168, 93), new(Home)],
            [home, SimulationReplay.ToCapture(inbox), home]);
        using var mailbox = new MailboxRewards(Assets);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.Equal(CaptureContext.Work, mailbox.CaptureMode);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var loop = new FrameLoop(device, mailbox, touch, CaptureRates.Default);
        await mailbox.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        output.WriteLine($"Mailbox entry and return at default capture rates: {watch.ElapsedMilliseconds} ms");
        Assert.InRange(watch.ElapsedMilliseconds, 0, 1500);
        Assert.Null(loop.Fault ?? touch.Fault);
        Assert.Equal(2, device.Index);
        Assert.Contains("没有可领取", mailbox.CompletionStatus);
        Assert.Equal(CaptureContext.Work, mailbox.CaptureMode);

        void Stamp(string name, int x, int y)
        {
            using var patch = Cv2.ImRead(Path.Combine(Assets, $"daily-cleanup/mail-{name}.png"));
            using var target = new Mat(inbox, new Rect(x, y, patch.Width, patch.Height));
            patch.CopyTo(target);
        }
    }

    [LocalReplay(Rank, Home)]
    public async Task HeldMenuRechecksBeforeEachRetryAndStopsAfterTwo()
    {
        using var nav = new TaskMenuNavigation(Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        List<string> messages = [];
        long seq = 0;
        var rank = Capture(Rank);
        var loading = new byte[FrameLoop.BufferSize];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            device.Entered.Reset();
            if (attempt > 0) await Task.Delay(750 * attempt + 35);
            Assert.True(Tick(loading));
            Assert.True(Tick(rank));
            Assert.Equal(attempt, device.DownCount);
            Assert.True(Tick(rank));
            Assert.True(device.Entered.Wait(500), nav.ReturnDiagnostic);
            Assert.Equal(new ScreenPoint(75, 50), device.LastPoint);
        }
        await Task.Delay(2300);
        Assert.True(Tick(loading));
        Assert.True(Tick(rank));
        Assert.True(Tick(rank));
        Assert.True(Tick(rank));
        Assert.Equal(3, device.DownCount);
        Assert.Equal(2, messages.Count(s => s.StartsWith("自动恢复 · 任务导航 · ")));
        Assert.False(Tick(Capture(Home)));
        Assert.StartsWith("恢复成功 · 任务导航 · ", messages[^1]);

        bool Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            nav.Recognize(frame, pixels);
            return nav.ReturnToHome(frame, touch, status: messages.Add);
        }
    }

    [LocalReplay(Rank)]
    public async Task UnknownPageRefreshesOnceWithoutInputOrExtendingTheDeadline()
    {
        using var nav = new TaskMenuNavigation(Assets);
        List<string> messages = [];
        using var daily = new DailySequence(messages.Add, navigation: nav);
        int starts = 0;
        daily.Add("测试任务", () => { starts++; return null; });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0, epoch = Qpc.Now - Qpc.Milliseconds(60_000);
        var loading = new byte[FrameLoop.BufferSize];
        Tick(Capture(Rank), 0);
        Tick(loading, 3);
        Tick(loading, 8);
        Tick(loading, 18);
        Assert.Equal("测试任务", daily.DiagnosticContext.Label);
        Assert.Contains("Unknown", daily.DiagnosticContext.Hint);
        Tick(loading, 40);
        Assert.Equal(0, starts);
        Assert.False(daily.Completion.IsCompleted);
        Assert.Empty(device.Presses);
        Assert.Single(messages, m => m.StartsWith("自动恢复 · 任务导航 · "));
        Assert.Single(messages, m => m.StartsWith("恢复失败 · 任务导航 · ") && m.Contains("保留进度"));

        void Tick(byte[] pixels, int seconds)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            frame = frame with { CapturedAt = epoch + Qpc.Milliseconds(seconds * 1000) };
            daily.Recognize(frame, pixels);
            daily.Decide(frame, touch);
        }
    }

    [LocalReplay(Tasks, Landing)]
    public async Task SnowReadsTheLandingPageTwiceBeforeActingDuringTheMenuCooldown()
    {
        using var snow = new WarmSnowDaily(Assets, _ => { }, true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        byte[] landing = Capture(Landing), tasks = Capture(Tasks);
        Tick(tasks);
        Assert.True(device.Entered.Wait(500));
        Assert.Equal(CaptureContext.Responsive, snow.CaptureMode);
        long started = Qpc.Now;
        device.Entered.Reset();
        await Task.Delay(100);
        Tick(landing);
        Assert.Single(device.Presses);
        Tick(landing);
        Assert.True(device.Entered.Wait(500));
        output.WriteLine($"Snow tasks to landing: {(Qpc.Now - started) * 1000 / System.Diagnostics.Stopwatch.Frequency} ms");
        Assert.True(Qpc.Now - started < Qpc.Milliseconds(1250));
        Assert.Equal(2, device.DownCount);
        Assert.False(snow.Completion.IsCompleted);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            snow.Recognize(frame, pixels);
            snow.Decide(frame, touch);
        }
    }

    private static string Assets => Path.Combine(Root!, "assets");
    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private static byte[] Capture(string file)
    {
        using var image = Cv2.ImRead(Path.Combine(Root!, file));
        return SimulationReplay.ToCapture(image);
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute(params string[] frames)
        {
            if (Root is not { } root || frames.Append("assets/daily-cleanup/rank.png").Any(f => !File.Exists(Path.Combine(root, f))))
                Skip = "需要本地实拍和识别资源。";
        }
    }
}
