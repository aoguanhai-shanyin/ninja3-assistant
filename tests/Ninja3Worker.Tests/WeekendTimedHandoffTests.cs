using System.Collections.Concurrent;
using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendTimedHandoffTests
{
    private const string Shots = "tests/fixtures/evidence/2026-12-19/weekend-185/race-";
    private const string Lobby = Shots + "lobby-plain.png";
    private const string Guide = Shots + "first-guide.png";
    private const string Hall = "tests/fixtures/evidence/2026-12-12/race-settlement/hall-185.png";
    private const string Home = "tests/fixtures/evidence/2026-12-12/race-settlement/home-185.png";
    private const string Running = Shots + "running.png";
    private const string Summary = Shots + "summary.png";
    private const string Standings = Shots + "score-after-wait.png";
    private const string Live = "tests/fixtures/evidence/2026-12-19/race-152/";
    private const string Notice = Live + "lobby-notice.png";
    private const string Quiet = Live + "lobby-no-notice.png";
    private const string Pending = Live + "tasks-pending.png";
    private const string Claimable = Shots + "tasks-claim.png";
    private const string Four = Shots + "four-claimed.png";
    private const string Five = Live + "tasks-claimed-185.png";
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 12, 0, 0, TimeSpan.FromHours(8));
    private static readonly ScreenPoint Match = new(990, 675);

    private const string Maintenance = "tests/fixtures/evidence/2026-12-17/maintenance/102629875-index1.png";

    [LocalReplay(Home, Maintenance)]
    public async Task WeekendRotationChecksMaintenanceWhileUsingCombatRateInMenus()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var navigation = new TaskMenuNavigation(Assets, ocr);
        using var daily = new DailySequence(_ => { }, clock: () => Start, navigation: navigation);
        var rotation = new WeekendRotation(Assets, ocr, WeekendRotation.ParseOptions("oni=daily"),
            (_, _) => throw new InvalidOperationException(), _ => { }, () => Start);
        daily.AddLongRunning("周末活动", () => new(rotation, rotation, rotation.Completion, rotation.Save));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        var home = Capture(Home);
        for (int i = 0; i < 50 && daily.CaptureMode != CaptureContext.Combat; i++)
        {
            var frame = new FrameStamp(++sequence, 1, Qpc.Now);
            daily.Recognize(frame, home);
            daily.Decide(frame, touch);
            await Task.Delay(10);
        }

        Assert.Equal(CaptureContext.Combat, daily.CaptureMode);
        var notice = Capture(Maintenance);
        Assert.True(MaintenanceNotice.HasBanner(notice));
        daily.Recognize(new(++sequence, 1, Qpc.Now), notice);
        Assert.Equal(CaptureContext.Responsive, daily.CaptureMode);
    }

    [LocalReplay]
    public async Task EveryWeekendActivityUsesTheConfiguredCombatRateBeforeEnteringBattle()
    {
        var rates = new CaptureRates(3, 17, 41);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var rotation = new WeekendRotation(Assets, ocr, WeekendRotation.ParseOptions("oni=daily"),
            (_, _) => throw new InvalidOperationException(), _ => { });
        using var oni = new WeekendOni(Assets, ocr, 2, _ => { });
        using var brawl = new WeekendBrawl(Assets, ocr, "daily", new(), _ => { }, () => { });
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        using var multiplayer = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited");
        using var sameScreen = new WeekendRace(Assets, ocr, model, "samescreen", "daily");

        foreach (var policy in new IFramePolicy[] { rotation, oni, brawl, multiplayer, sameScreen })
        {
            Assert.Equal(41, rates.For(policy.CaptureMode));
            Assert.True(policy.CanCheckMaintenance);
        }
    }

    [Fact]
    public void StartMarkerCannotOpenMatchingOnAFlatLoadingFrame()
    {
        WeekendScores marker = new(new HashSet<string> { "start-current" }, []);
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        Assert.False(WeekendVision.HasCurrentRaceStart(marker, rgba));
        rgba.SetTo(new Scalar(110, 200, 242, 255));
        Assert.False(WeekendVision.HasCurrentRaceStart(marker, rgba));
    }

    [Fact]
    public void StartMarkerNeedsTheVisibleButtonEvenDuringTheLobbyAnimation()
    {
        // Force the same false marker observed on the GPU, including in CPU-only replay.
        WeekendScores marker = new(new HashSet<string> { "start-current" }, []);
        foreach (string name in new[] { "start-loading", "start-empty", "start-queued", "race-score-after-wait" })
            Assert.False(Visible(name, marker), name);
        foreach (string name in new[] { "start-ready", "race-lobby-plain", "race-lobby-glint", "race-lobby-tasks",
            "lobby-notice", "lobby-no-notice" })
            Assert.True(Visible(name, marker), name);
        Assert.False(Visible("race-lobby-plain", new(new HashSet<string>(), [])));

        static bool Visible(string name, WeekendScores scores)
        {
            // Retain the full color sample and both dark borders at their original coordinates.
            using var rgba = TestFrames.Read("WeekendStart", name, new Rect(875, 638, 225, 72));
            return WeekendVision.HasCurrentRaceStart(scores, rgba);
        }
    }

    [LocalReplay(Running)]
    public async Task ADisappearingStepCannotRestartJumpingOnTheCaveSpring()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        var events = new List<string>();
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited",
            clock: () => Start, report: events.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        using var shot = Cv2.ImRead(Path.Combine(Root!, Running));
        // Only the course marker, cave colour and step edge change between frames.
        var cave = new Scalar(39, 91, 147);
        Cv2.Rectangle(shot, new Rect(135, 124, 955, 301), cave, -1);
        await Feed(424, crest: false);
        Assert.Contains(events, value => value.Contains("洞窟弹簧前的高台"));
        await Feed(426, crest: true);
        Assert.Contains(events, value => value.Contains("洞窟连跳"));
        int before = device.Presses.Count;
        await Feed(427, crest: false);
        await Feed(428, crest: false);
        await Feed(433, crest: false);
        Assert.Single(events, value => value.Contains("洞窟弹簧前的高台"));
        Assert.Empty(device.Presses.Skip(before));

        async Task Feed(int x, bool crest)
        {
            var blue = new Scalar(163, 82, 47);
            Cv2.Rectangle(shot, new Rect(238, 35, 712, 24), Scalar.Black, -1);
            Cv2.Rectangle(shot, new Rect(x - 21, 35, 43, 9), blue, -1);
            Cv2.FillConvexPoly(shot, [new(x - 10, 44), new(x + 10, 44), new(x, 59)], blue);
            Cv2.Rectangle(shot, new Rect(320, 414, 86, 64), crest ? Scalar.Black : cave, -1);
            var pixels = SimulationReplay.ToCapture(shot);
            for (int i = 0; i < 6; i++)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                race.Recognize(stamp, pixels);
                bool fresh = Qpc.Now - stamp.CapturedAt < Qpc.Milliseconds(180);
                race.Decide(stamp, touch);
                await Task.Delay(40);
                if (fresh) return;
            }
            Assert.Fail("No fresh race frame");
        }
    }

    [LocalReplay(Shots + "pressed.png", Shots + "pressed-glint.png", Live + "start-loading.png",
        Live + "start-queued.png", Shots + "admitted.png")]
    public async Task CompressedStartButtonRetriesOnlyAnUnconfirmedMatch()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited", clock: () => Start, report: _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        var pressed = Capture(Shots + "pressed.png");
        var glint = Capture(Shots + "pressed-glint.png");

        // A pressed image alone must not start a new match or offer a handoff.
        await Pump(pressed);
        await Pump(pressed);
        Assert.Empty(device.Presses);
        var lobby = Capture(Lobby);
        for (int i = 0; i < 6 && device.Presses.IsEmpty; i++) await Pump(lobby);
        Assert.Equal(Match, Assert.Single(device.Presses));

        await Pump(pressed);
        Assert.False(race.CanYield);
        Assert.Single(device.Presses);
        await Task.Delay(6100);
        await Pump(Capture(Live + "start-loading.png"));
        await Pump(Capture(Live + "start-queued.png"));
        Assert.Single(device.Presses);

        await Pump(glint);
        await Pump(pressed, stale: true);
        Assert.Single(device.Presses);
        Assert.False(race.CanYield);
        for (int i = 0; i < 5 && device.Presses.Count < 2; i++) await Pump(pressed);
        Assert.Equal([Match, Match], device.Presses.ToArray());
        Assert.False(race.CanYield);
        await Pump(Capture(Shots + "admitted.png"));
        await Pump(pressed);
        Assert.Equal(2, device.Presses.Count);
        Assert.False(race.Completion.IsCompleted);

        async Task Pump(byte[] pixels, bool stale = false)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            if (stale) frame = frame with { CapturedAt = frame.CapturedAt - Qpc.Milliseconds(300) };
            race.Recognize(frame, pixels);
            race.Decide(frame, touch);
            await Task.Delay(50);
        }
    }

    [LocalReplay]
    public async Task EmptyTaskSlotOffersTheSchedulerATurnBeforeMatching()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited", clock: () => Start, report: _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var lobby = Capture(Lobby);
        bool offered = false;
        for (int i = 1; i <= 8 && device.Presses.IsEmpty; i++)
        {
            Assert.True(touch.TryStamp(i, out var frame));
            race.Recognize(frame, lobby);
            // DailySequence evaluates the checkpoint before Decide on the same frame.
            offered |= race.CanYield;
            race.Decide(frame, touch);
            await Task.Delay(40);
        }
        Assert.True(offered, "空任务位大厅在开始匹配前未向调度器交接。");
        Assert.Equal(Match, Assert.Single(device.Presses));
        Assert.False(race.CanYield);
        Assert.False(race.IsExtra);
        Assert.False(race.Completion.IsCompleted);
    }

    [LocalReplay(Guide, Hall, Home, Running, Summary, Standings)]
    public async Task TimersWaitForStandingsThenCheckAllThreeTasksAndResumeTheSameRace()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        var now = Start;
        var events = new ConcurrentQueue<string>();
        var messages = new ConcurrentQueue<string>();
        var matches = new WeekendMatchProgress();
        var starts = new ConcurrentQueue<(string Id, string Mode)>();
        var options = WeekendRotation.ParseOptions("multiplayer=unlimited,samescreen=25,oni=daily,brawl=unlimited");
        var rotation = new WeekendRotation(Assets, ocr, options, (id, mode) =>
        {
            starts.Enqueue((id, mode));
            var race = new WeekendRace(Assets, ocr, model, id, mode, matches, () => events.Enqueue("settled"),
                clock: () => now, report: messages.Enqueue);
            return Task.FromResult(new DailySequence.Entry(race, race, race.Completion, () => events.Enqueue("saved")));
        }, messages.Enqueue, () => now);
        using var daily = new DailySequence(messages.Enqueue, clock: () => now, stayOnline: true);
        // The house deadline survives restart. Pet and village report their deadlines during their first visits.
        daily.Add("小屋修炼", () => Check("house"), recheckAt: Start.AddMinutes(1), periodic: true);
        daily.AddLongRunning("忍村试炼", () => Check("village"), periodic: true);
        daily.Add("通灵兽巡逻", () => Check("pet"), periodic: true);
        daily.AddLongRunning("周末活动", () => new(rotation, rotation, rotation.Completion, rotation.Save,
            () => rotation.RecheckAt), eligible: () => WeekendRotation.IsOpen(now), afterOtherTasks: true, background: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        // The guide dispatches the real multiplayer policy without depending on hall-card OCR.
        await Press(Guide, new(1081, 653));
        await Press(Lobby, Match);
        await Until(Running, () => messages.Any(m => m.Contains("比赛进行中")));
        now = Start.AddMinutes(1);
        var running = Capture(Running);
        for (int i = 0; i < 3; i++) await Pump(running);
        Assert.False(rotation.CanCheckMaintenance);
        await Press(Summary, new(640, 667));
        Assert.Equal(["village", "pet"], events.ToArray());
        Assert.Equal(0, matches.Completed);
        Assert.False(rotation.Parked);
        Assert.DoesNotContain(new ScreenPoint(65, 45), device.Presses);

        await Press(Standings, new(1145, 681));
        await Press(Lobby, new(65, 45));
        await Press(Hall, new(50, 45));
        Assert.Single(device.Presses, point => point == Match);
        Assert.Equal(["village", "pet", "settled"], events.ToArray());
        Assert.False(rotation.Parked);

        await Press(Home, new(864, 612));
        Assert.Equal(["village", "pet", "settled", "house-parked", "village-parked", "pet-parked"], events.ToArray());
        Assert.False(rotation.Parked);
        // Home has reopened the hall. Resume at its destination, skipping the OCR-only card selection.
        await Press(Lobby, Match);
        Assert.Equal(("multiplayer", "unlimited"), Assert.Single(starts));
        Assert.Equal(1, matches.Completed);
        Assert.Equal(2, device.Presses.Count(point => point == Match));
        Assert.False(rotation.Completion.IsCompleted);
        Assert.False(daily.Completion.IsCompleted);

        DailySequence.Entry Check(string name)
        {
            var check = new CompletedCheck();
            return new(check, check, Task.CompletedTask, () => events.Enqueue(rotation.Parked ? name + "-parked" : name),
                () => now.AddMinutes(1));
        }

        async Task Press(string file, ScreenPoint expected)
        {
            int before = device.Presses.Count;
            await Until(file, () => device.Presses.Skip(before).Contains(expected));
        }

        async Task Until(string file, Func<bool> reached)
        {
            var pixels = Capture(file);
            // The first frame also waits for the child policy to load its resources on a worker thread.
            long deadline = Qpc.Now + Qpc.Milliseconds(file == Guide ? 40_000 : 12_000);
            while (!reached() && Qpc.Now < deadline) await Pump(pixels);
            Assert.True(reached(), $"{Path.GetFileName(file)}: {string.Join(" / ", messages)}; {string.Join(", ", device.Presses)}");
        }

        async Task Pump(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            daily.Recognize(frame, pixels);
            daily.Decide(frame, touch);
            await Task.Delay(35);
        }
    }

    [LocalReplay(Notice, Quiet, Pending, Claimable, Four, Five, Running, Standings)]
    public async Task UnlimitedRacesCheckOnceThenFollowTheRewardDotUntilAllFiveStampsAreConfirmed()
    {
        Assert.True(HasNotice(Notice));
        Assert.False(HasNotice(Quiet));
        Assert.False(HasNotice(Lobby));
        Assert.False(HasNotice(Four));
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        var matches = new WeekendMatchProgress();
        int running = 0;
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited", matches,
            clock: () => Start, report: message => { if (message.Contains("比赛进行中")) running++; });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        ScreenPoint open = new(990, 50), close = new(1160, 105), collect = new(1110, 680), confirm = new(1145, 681);

        // A visible task icon without a dot still needs the first inspection.
        await Press(Quiet, open);
        await Press(Pending, close);
        Assert.False(race.IsExtra);
        await Press(Quiet, Match);
        await Settle();
        await Press(Quiet, Match);
        await Settle();

        await Press(Notice, open);
        await Press(Claimable, collect);
        await Press(Four, close);
        Assert.False(race.IsExtra);
        await Press(Quiet, Match);
        await Settle();

        // Four visible stamps cannot suppress another notice. Only the fifth stamp can.
        await Press(Notice, open);
        await Press(Five, close);
        Assert.True(race.IsExtra, "第五枚已领取印章只露出上沿，仍应确认今日五项全领。");
        await Press(Notice, Match);
        await Settle();
        await Press(Notice, Match);
        Assert.Equal(4, matches.Completed);
        Assert.Equal(5, device.Presses.Count(point => point == Match));
        Assert.Equal(3, device.Presses.Count(point => point == open));
        Assert.False(race.Completion.IsCompleted);

        static bool HasNotice(string file)
        {
            using var shot = Cv2.ImRead(Path.Combine(Root!, file));
            using var rgba = shot.CvtColor(ColorConversionCodes.BGR2RGBA);
            return WeekendVision.HasDailyRewardNotice(rgba);
        }

        async Task Settle()
        {
            int expected = matches.Completed + 1;
            await Until(Running, () => running == expected);
            await Press(Standings, confirm);
            Assert.Equal(expected, matches.Completed);
        }

        async Task Press(string file, ScreenPoint expected)
        {
            int before = device.Presses.Count;
            bool MenuPress(ScreenPoint p) => p == open || p == close || p == collect || p == Match || p == confirm;
            bool offered = await Until(file, () => device.Presses.Skip(before).Any(MenuPress));
            Assert.Equal(expected, Assert.Single(device.Presses.Skip(before), MenuPress));
            if (file is Quiet or Notice)
                Assert.True(offered, "无论是否亮起领取红点，安全大厅都应允许到期任务先行。");
        }

        async Task<bool> Until(string file, Func<bool> reached)
        {
            var pixels = Capture(file);
            bool offered = false;
            long deadline = Qpc.Now + Qpc.Milliseconds(12_000);
            while (!reached() && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++seq, out var frame));
                race.Recognize(frame, pixels);
                offered |= race.CanYield;
                race.Decide(frame, touch);
                await Task.Delay(40);
            }
            Assert.True(reached(), $"{Path.GetFileName(file)} 未触发预期操作，已结算 {matches.Completed} 场。");
            return offered;
        }
    }

    private sealed class CompletedCheck : IFramePolicy, IDisposable
    {
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) => throw new InvalidOperationException("已完成的复查不应操作游戏。");
        public void Dispose() { }
    }

    private static byte[] Capture(string file)
    {
        using var shot = Cv2.ImRead(Path.Combine(Root!, file));
        return SimulationReplay.ToCapture(shot);
    }

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private static string Assets => Path.Combine(Root!, "dist/Ninja3Assistant/worker/assets");

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute(params string[] files)
        {
            if (Root is not { } root || !File.Exists(Path.Combine(Assets, "weekend-matcher/template-match.onnx")) ||
                files.Append(Lobby).Any(file => !File.Exists(Path.Combine(root, file))))
                Skip = "需要多人竞速实拍及本地匹配和识别模型。";
        }
    }
}
