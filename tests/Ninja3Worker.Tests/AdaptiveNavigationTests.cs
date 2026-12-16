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
