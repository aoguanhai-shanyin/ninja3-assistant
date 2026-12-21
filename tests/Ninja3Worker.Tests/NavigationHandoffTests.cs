using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace Ninja3Worker;

public sealed class NavigationHandoffTests(ITestOutputHelper output)
{
    private const string Rank = "tests/fixtures/evidence/2026-12-09/rank-exit-152/live-101329.png";
    private const string Home = "tests/fixtures/evidence/2026-12-09/bounty-invite-152/lobby-1.png";
    private const string Race = "tests/fixtures/evidence/2026-12-12/race-settlement/";
    private const string Village = "tests/fixtures/evidence/2026-12-19/weekend-185/082306-837.png";

    [LocalReplay(Village, Race + "hall-185.png", Race + "home-185.png")]
    public async Task LeavingVillageDoesNotHandTheTransitionFrameToFamilyWar()
    {
        using var navigation = new TaskMenuNavigation(Path.Combine(Repository!.FullName, "assets"));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        var village = Capture(Village);
        var hall = Capture(Race + "hall-185.png");
        var home = Capture(Race + "home-185.png");
        var transition = new byte[village.Length];

        // A war already in progress may have no generic menu classification at startup.
        Assert.False(Tick(transition));
        Assert.True(Tick(village));
        Assert.True(Tick(village));
        Assert.True(device.Entered.Wait(500), navigation.EntryDiagnostic);
        Assert.Equal(new ScreenPoint(58, 53), Assert.Single(device.Presses));
        device.Entered.Reset();
        Assert.True(Tick(transition), navigation.EntryDiagnostic);
        Assert.True(Tick(hall));
        Assert.True(Tick(hall));
        Assert.True(device.Entered.Wait(500), navigation.EntryDiagnostic);
        Assert.Equal(new ScreenPoint(65, 50), device.LastPoint);
        Assert.False(Tick(home));
        Assert.Equal(2, device.Presses.Count);

        bool Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            navigation.Recognize(frame, pixels);
            return navigation.ReturnToHome(frame, touch, TaskMenuDestination.FamilyWar);
        }
    }

    [LocalReplay(Race + "hall-185.png", "assets/family-war/remaining.png")]
    public async Task ResumedWarExitsAConfirmedGatheringHallWithoutLosingItsProgress()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(assets);
        using var war = new FamilyWarActivity(assets, ocr, true, true, _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        war.Resume();
        var hall = Capture(Race + "hall-185.png");
        long seq = 0;
        Tick(hall);
        Assert.Empty(device.Presses);
        Tick(new byte[hall.Length]);
        Tick(hall);
        Assert.Empty(device.Presses);
        Tick(hall);
        Assert.True(device.Entered.Wait(500));
        Assert.Equal(new ScreenPoint(65, 50), Assert.Single(device.Presses));
        Assert.False(war.Completion.IsCompleted);
        Assert.False(war.Parked);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            war.Recognize(frame, pixels);
            war.Decide(frame, touch);
        }
    }

    [LocalReplay(Race + "retry-185.png", Race + "matching-185.png", Race + "hall-185.png", Race + "home-185.png")]
    public async Task RaceRetryLeavesOnlyTheIdleLobbyAndWaitsForHome()
    {
        using var navigation = new TaskMenuNavigation(Path.Combine(Repository!.FullName, "assets"));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        byte[] home = Capture(Race + "home-185.png"), matching = Capture(Race + "matching-185.png");
        byte[] hall = Capture(Race + "hall-185.png");
        using var image = Cv2.ImRead(Path.Combine(Repository.FullName, Race + "retry-185.png"));
        byte[] lobby = SimulationReplay.ToCapture(image);
        Cv2.Rectangle(image, new Rect(30, 10, 78, 76), Scalar.Black, -1);
        byte[] missingArrow = SimulationReplay.ToCapture(image);

        Assert.False(Tick(home));
        Assert.True(Tick(matching));
        Assert.True(Tick(matching));
        Assert.True(navigation.AwaitingKnownPage);
        Assert.NotEqual("已确认到达", navigation.ReturnDiagnostic);
        Assert.True(Tick(missingArrow));
        Assert.True(navigation.AwaitingKnownPage);
        Assert.True(Tick(lobby));
        Assert.Empty(device.Presses);
        Assert.True(Tick(lobby));
        Assert.True(device.Entered.Wait(500), navigation.EntryDiagnostic);
        Assert.Equal(new ScreenPoint(65, 45), Assert.Single(device.Presses));
        device.Entered.Reset();
        Assert.True(Tick(hall));
        Assert.True(Tick(hall));
        Assert.True(device.Entered.Wait(500), navigation.EntryDiagnostic);
        Assert.Equal(new ScreenPoint(65, 50), device.LastPoint);
        Assert.False(Tick(home));
        Assert.Equal("已确认到达", navigation.ReturnDiagnostic);

        bool Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            navigation.Recognize(frame, pixels);
            return navigation.ReturnToHome(frame, touch);
        }
    }

    private const string SundaySettlement = "tests/fixtures/evidence/2026-12-13/race-settlement/result-20261213.png";

    [LocalReplay(SundaySettlement, Race + "retry-185.png", Race + "hall-185.png", Race + "home-185.png")]
    public async Task StrandedRaceResultIsConfirmedBeforeTheNextHomeTask()
    {
        using var navigation = new TaskMenuNavigation(Path.Combine(Repository!.FullName, "assets"));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;

        await ExpectExit(SundaySettlement, new(1145, 681));
        await ExpectExit(Race + "retry-185.png", new(65, 45));
        await ExpectExit(Race + "hall-185.png", new(65, 50));
        Assert.False(Tick(Capture(Race + "home-185.png")));
        Assert.Equal("已确认到达", navigation.ReturnDiagnostic);
        Assert.Equal(3, device.Presses.Count);

        async Task ExpectExit(string path, ScreenPoint expected)
        {
            device.Entered.Reset();
            byte[] pixels = Capture(path);
            Assert.True(Tick(pixels)); // Transition to this page is not a tap.
            Assert.False(device.Entered.IsSet);
            Assert.True(Tick(pixels));
            Assert.True(device.Entered.Wait(500), navigation.EntryDiagnostic);
            Assert.Equal(expected, device.LastPoint);
            await Task.Delay(80); // Let the previous tap release before changing scenes.
        }

        bool Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var frame));
            navigation.Recognize(frame, pixels);
            return navigation.ReturnToHome(frame, touch);
        }
    }

    [LocalReplay]
    public async Task VerifiedReturnLeavesRankAndAdmitsTheNextHomeTask()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var navigation = new TaskMenuNavigation(assets, ocr);
        using var daily = new DailySequence(_ => { }, navigation: navigation);
        int starts = 0;
        daily.Add("A级悬赏", () => { Interlocked.Increment(ref starts); return null; });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        byte[] rank = Capture(Rank), home = Capture(Home);

        for (int i = 0; i < 10 && device.Presses.IsEmpty; ++i)
        {
            Tick(rank);
            await Task.Delay(50);
        }
        Assert.Equal(new ScreenPoint(75, 50), Assert.Single(device.Presses));
        Assert.Equal(0, starts);
        Assert.Equal(0, ocr.Submissions);
        Tick(rank); // A press on a held page is not successful navigation.
        Assert.Equal("返回已按下，尚未确认离开", navigation.ReturnDiagnostic);
        Assert.Equal(0, starts);
        for (int i = 0; i < 40 && !daily.Completion.IsCompleted; ++i)
        {
            Tick(home);
            await Task.Delay(25);
        }
        await daily.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, starts);
        Assert.Equal("已确认到达", navigation.ReturnDiagnostic);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            daily.Recognize(stamp, pixels);
            double ageMs = (Qpc.Now - stamp.CapturedAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            output.WriteLine($"{navigation.EntryDiagnostic}; age={ageMs:F2} ms");
            daily.Decide(stamp, touch);
        }
    }

    [LocalReplay]
    public async Task FailedRankCheckDoesNotSaveAndNextTaskWaitsForAConfirmedHomeFrame()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var navigation = new TaskMenuNavigation(assets, ocr);
        var events = new List<string>();
        using var daily = new DailySequence(events.Add, navigation: navigation);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0, passed = 0;
        int saves = 0, nextStarts = 0;
        daily.Add("忍阶奖励", () =>
        {
            var rank = new RankRewards(Path.Combine(Repository!.FullName, "assets"), ocr, () => Qpc.Now + passed);
            return new(rank, rank, rank.Completion, () => saves++);
        });
        daily.Add("邮件奖励", () => { nextStarts++; return null; });
        byte[] rankFrame = Capture(Rank), home = Capture(Home);
        for (int i = 0; i < 80 && !events.Contains("正在检查忍阶奖励。"); i++)
        {
            Tick(home);
            await Task.Delay(15);
        }
        Assert.Contains("正在检查忍阶奖励。", events);
        Tick(rankFrame, expired: true);
        Tick(rankFrame, expired: true);
        passed = Qpc.Milliseconds(37_000);
        for (int i = 0; i < 80 && !events.Any(s => s.Contains("未确认忍阶奖励")); i++)
        {
            Tick(rankFrame, expired: true);
            await Task.Delay(15);
        }
        Assert.Contains(events, s => s.Contains("未确认忍阶奖励"));
        Assert.Equal(0, saves);

        // A verified exit on an old capture is still not valid input.
        Tick(rankFrame, expired: true);
        Assert.Empty(device.Presses);
        Assert.Equal(0, nextStarts);
        for (int i = 0; i < 40 && device.Presses.IsEmpty; i++)
        {
            Tick(rankFrame);
            await Task.Delay(35);
        }
        Assert.Equal(new ScreenPoint(75, 50), Assert.Single(device.Presses));
        Tick(rankFrame);
        Assert.Equal(0, nextStarts);
        for (int i = 0; i < 90 && nextStarts == 0; i++)
        {
            Tick(home);
            await Task.Delay(15);
        }
        Assert.Equal(1, nextStarts);
        Assert.Equal(0, saves);

        void Tick(byte[] frame, bool expired = false)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            if (expired) stamp = stamp with { CapturedAt = stamp.CapturedAt - Qpc.Milliseconds(500) };
            daily.Recognize(stamp, frame);
            daily.Decide(stamp, touch);
        }
    }

    [LocalReplay("assets/warm-snow/gear-close.png", "assets/warm-snow/gear-menu.png", "assets/warm-snow/gear-pick.png")]
    public async Task OnlySelectedSoloSnowMayResumeFromItsVerifiedRelicPage()
    {
        using var gear = WarmSnowFrames.Read("relic-blue-heart");
        using var bgr = gear.CvtColor(ColorConversionCodes.RGBA2BGR);
        byte[] positive = SimulationReplay.ToCapture(bgr);
        using var obscured = bgr.Clone();
        using var close = obscured.SubMat(new Rect(1118, 63, 95, 95));
        close.SetTo(Scalar.Black);
        byte[] noClose = SimulationReplay.ToCapture(obscured);
        using var menu = bgr.SubMat(new Rect(10, 2, 100, 94));
        menu.SetTo(Scalar.Black);
        byte[] noMenu = SimulationReplay.ToCapture(bgr);
        using var nav = new TaskMenuNavigation(Path.Combine(Repository!.FullName, "assets"));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        foreach (string task in new[] { "雪落忍界多人日常", "邮件奖励", "雪落忍界单人日常", "雪落忍界单人探索" })
        {
            using var daily = new DailySequence(_ => { }, navigation: nav);
            var run = new TimedHandoffTests.LongActivity([]);
            daily.AddLongRunning(task, () => new(run, run, run.Completion, () => { }));
            foreach (var pixels in new[] { new byte[FrameLoop.BufferSize], noClose, noMenu })
            {
                Tick(pixels);
                Assert.Null(daily.DiagnosticContext.Label);
            }
            Tick(positive);
            if (task is "雪落忍界多人日常" or "邮件奖励")
                Assert.Null(daily.DiagnosticContext.Label);
            else
                Assert.Equal(task, daily.DiagnosticContext.Label);
            Assert.Empty(device.Presses);

            void Tick(byte[] pixels)
            {
                Assert.True(touch.TryStamp(++seq, out var frame));
                daily.Recognize(frame, pixels);
                daily.Decide(frame, touch);
            }
        }
    }

    private static byte[] Capture(string file)
    {
        using var image = Cv2.ImRead(Path.Combine(Repository!.FullName, file));
        return SimulationReplay.ToCapture(image);
    }

    private static DirectoryInfo? Repository
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir;
            return null;
        }
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute(params string[] frames)
        {
            if (frames.Length == 0) frames = [Rank, Home];
            if (Repository is not { } repo || frames.Append("assets/daily-cleanup/rank.png")
                .Any(file => !File.Exists(Path.Combine(repo.FullName, file))))
                Skip = "需要本地实拍和识别资源。";
        }
    }
}
