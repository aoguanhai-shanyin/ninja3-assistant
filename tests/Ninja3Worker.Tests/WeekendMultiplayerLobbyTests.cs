using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendMultiplayerLobbyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReenteringARaceRestartsTheHallSearchEvenBeforeMatchingRecovers(bool lobby)
    {
        var search = new RaceHallSearch();
        for (int visit = 0; visit < 3; visit++)
        {
            Assert.Equal(visit > 0, search.HasVisited);
            for (int i = 0; i < 2; i++)
            {
                Assert.Equal(RaceHallAction.Swipe, search.Choose(false, false));
                search.Swiped();
                search.Arrived(WeekendPhase.Unknown);
            }
            // The previous OCR result arrives as the right hand card settles.
            Assert.Equal(RaceHallAction.Recheck, search.Choose(true, false));
            Assert.Equal(RaceHallAction.Enter, search.Choose(true, true));
            search.Arrived(lobby ? WeekendPhase.Lobby : WeekendPhase.Ranking);
            search.Arrived(WeekendPhase.Hall);
        }
    }

    [Fact]
    public void SearchExhaustionDoesNotHideACardAppearingAfterTheLastSwipe()
    {
        var search = new RaceHallSearch();
        for (int i = 0; i < 3; i++)
        {
            search.Arrived(WeekendPhase.Hall);
            search.Swiped();
        }
        Assert.Equal(RaceHallAction.Stop, search.Choose(false, false));
        Assert.False(search.HasVisited);
        Assert.Equal(RaceHallAction.Recheck, search.Choose(true, false));
        Assert.Equal(RaceHallAction.Enter, search.Choose(true, true));
        search.Arrived(WeekendPhase.Ranking);
        for (int i = 0; i < 3; i++) search.Swiped();
        Assert.Equal(RaceHallAction.Stop, search.Choose(false, true));
        Assert.True(search.HasVisited);
    }

    private const string Shots = "tests/fixtures/evidence/2026-12-19/weekend-185";

    [LocalReplay("race-lobby-plain.png", "race-running.png")]
    public async Task RequestedHandoffPreventsRequeueOnTheFrameThatSettlesFromLobby()
    {
        await using var ocr = new OcrQueue(Assets);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        var progress = new WeekendMatchProgress();
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited", progress,
            clock: () => new DateTimeOffset(2026, 12, 20, 19, 55, 0, TimeSpan.FromHours(8)), report: _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        await Feed("race-running.png");
        await Feed("race-lobby-plain.png");
        await Task.Delay(3050);
        await Feed("race-lobby-plain.png");
        Assert.Equal(1, progress.Completed);
        Assert.DoesNotContain(new ScreenPoint(990, 675), device.Presses);
        Assert.Contains(new ScreenPoint(65, 45), device.Presses);
        Assert.False(race.Completion.IsCompleted);

        async Task Feed(string name)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Shots, name));
            var pixels = SimulationReplay.ToCapture(image);
            for (int i = 0; i < 5; ++i)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                race.Recognize(stamp, pixels);
                if (race.AcceptsHandoffRequest) race.RequestHandoff(true);
                race.Decide(stamp, touch);
                await Task.Delay(75);
            }
        }
    }

    [LocalReplay]
    public async Task FirstVisitAndEmptyTaskSlotUseTheirOwnButtons()
    {
        await using var ocr = new OcrQueue(Assets);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        await Check("race-lobby-plain.png", new(990, 675));
        await Check("race-lobby-glint.png", new(990, 675));
        await Check("race-first-guide.png", new(1081, 653));
        await Check("race-first-intro.png", new(1065, 635));
        await Check("race-lobby-tasks.png", new(990, 50));

        async Task Check(string name, ScreenPoint expected)
        {
            using var shot = Cv2.ImRead(Path.Combine(Root!, Shots, name));
            var pixels = SimulationReplay.ToCapture(shot);
            int settlements = 0;
            var messages = new List<string>();
            using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited",
                matchFinished: () => settlements++, clock: () => new DateTimeOffset(2026, 12, 19, 11, 28, 0, TimeSpan.FromHours(8)),
                report: messages.Add);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            for (int i = 1; i <= 6 && Volatile.Read(ref device.UpCount) == 0; i++)
            {
                Assert.True(touch.TryStamp(i, out var stamp));
                race.Recognize(stamp, pixels);
                race.Decide(stamp, touch);
                await Task.Delay(90);
            }
            Assert.Equal(expected, Assert.Single(device.Presses));
            Assert.Equal(expected == new ScreenPoint(990, 675), messages.Any(m => m.Contains("等待匹配")));
            Assert.Equal(0, settlements);
            Assert.False(race.Completion.IsCompleted);
            Assert.False(race.IsExtra);
        }
    }

    [LocalReplay("race-ready.png", "race-admitted.png", "race-players.png", "race-running.png",
        "race-summary.png", "race-spectate-lobby.png", "race-pending-lobby.png", "race-score-after-wait.png",
        "race-spectate-after-score.png")]
    public async Task OnlyTheFinalStandingsConfirmAnEliminatedRacer()
    {
        await using var ocr = new OcrQueue(Assets);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        int settlements = 0;
        var progress = new WeekendMatchProgress();
        var messages = new List<string>();
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited",
            progress, () => settlements++, clock: () => new DateTimeOffset(2026, 12, 19, 11, 35, 0, TimeSpan.FromHours(8)),
            report: messages.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        var refresh = new ScreenPoint(50, 45);
        var refreshWindows = new List<(long Start, long End)>();
        await Feed("race-lobby-plain.png");
        Assert.Equal(new ScreenPoint(990, 675), Assert.Single(device.Presses));
        await Task.Delay(1450);
        await Feed("race-ready.png");
        Assert.Equal(new ScreenPoint(640, 579), device.LastPoint);
        await Feed("race-admitted.png");
        await Feed("race-players.png");
        Assert.Equal([new ScreenPoint(990, 675), new ScreenPoint(640, 579)], device.Presses.ToArray());
        Assert.Single(messages, message => message.Contains("等待匹配"));
        Assert.DoesNotContain(messages, message => message.Contains("比赛进行中"));
        await Feed("race-running.png");
        Assert.Single(messages, message => message.Contains("比赛进行中"));
        int beforeSummary = device.Presses.Count;
        await Feed("race-summary.png");
        // Skating steps from the last live frame can still complete during
        // recognition. The summary may never press any of the five play rows.
        Assert.DoesNotContain(device.Presses.Skip(beforeSummary),
            p => p.X >= 240 && p.Y is >= 248 and <= 594);
        Assert.Equal(new ScreenPoint(640, 667), device.LastPoint);
        Assert.Equal(0, settlements);
        await Task.Delay(800);
        await Feed("race-spectate-lobby.png");
        await Feed("race-pending-lobby.png", repeats: 1);
        Assert.DoesNotContain(new ScreenPoint(860, 668), device.Presses);
        Assert.DoesNotContain(new ScreenPoint(990, 50), device.Presses);
        Assert.Equal(0, progress.Completed);
        await Feed("race-score-after-wait.png");
        Assert.Equal(1, settlements);
        Assert.Equal(1, progress.Completed);
        Assert.Equal(new ScreenPoint(1145, 681), device.LastPoint);
        Assert.Contains(messages, m => m.Contains("等待其他选手"));
        Assert.Contains(messages, m => m.Contains("选手加载页"));
        Assert.All(messages, m => Assert.StartsWith("多人竞速", m));
        Assert.False(race.Completion.IsCompleted);
        await Task.Delay(850);
        await Feed("race-spectate-after-score.png", repeats: 4);
        Assert.Single(device.Presses, p => p == refresh);
        var first = Assert.Single(refreshWindows);
        await Feed("race-score-after-wait.png", repeats: 1);
        await Feed("race-spectate-after-score.png", repeats: 3);
        // CPU inference can itself span five seconds on a busy machine. Verify
        // elapsed time between the two decisions instead of assuming a frame rate.
        if (refreshWindows.Count == 1)
        {
            long left = first.End + Qpc.Milliseconds(5050) - Qpc.Now;
            if (left > 0) await Task.Delay(TimeSpan.FromSeconds((double)left / System.Diagnostics.Stopwatch.Frequency));
            await Feed("race-spectate-after-score.png", repeats: 3);
        }
        Assert.Equal(2, refreshWindows.Count);
        Assert.True(refreshWindows[1].End - first.Start >= Qpc.Milliseconds(5000));
        Assert.Equal(2, device.Presses.Count(p => p == refresh));
        Assert.DoesNotContain(new ScreenPoint(860, 668), device.Presses);
        Assert.Equal(1, settlements);
        Assert.Equal(1, progress.Completed);

        async Task Feed(string name, int repeats = 3)
        {
            using var shot = Cv2.ImRead(Path.Combine(Root!, Shots, name));
            var pixels = SimulationReplay.ToCapture(shot);
            int before = device.Presses.Count;
            for (int i = 0; i < repeats; i++)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                race.Recognize(stamp, pixels);
                long start = Qpc.Now;
                race.Decide(stamp, touch);
                long end = Qpc.Now;
                await Task.Delay(90);
                if (device.Presses.Count(p => p == refresh) > refreshWindows.Count)
                {
                    refreshWindows.Add((start, end));
                    break;
                }
                if (name is "race-lobby-plain.png" or "race-ready.png" && device.Presses.Count > before)
                    break;
            }
        }
    }

    [LocalReplay("race-running.png", "race-lobby-plain.png", "../race-152/end-51-place.png",
        "../race-152/end-51-hud.png", "../race-152/end-51-score.png")]
    public async Task FinishingHudBetweenPlacementAndScoresCannotStartASecondRace()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        int settlements = 0;
        var progress = new WeekendMatchProgress();
        var messages = new List<string>();
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited",
            progress, () => settlements++, clock: () => new DateTimeOffset(2026, 12, 19, 18, 33, 0, TimeSpan.FromHours(8)),
            report: messages.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;

        await Feed("race-running.png");
        await Feed("../race-152/end-51-place.png");
        Assert.Equal(1, settlements);
        int afterFinish = device.Presses.Count;
        await Feed("../race-152/end-51-hud.png");
        await Feed("../race-152/end-51-score.png");
        Assert.Equal(1, settlements);
        Assert.Equal(1, progress.Completed);
        Assert.Single(messages, message => message.Contains("比赛进行中"));
        Assert.DoesNotContain(device.Presses.Skip(afterFinish), p => p.X is 190 or 1090 or 380 or 900);

        await Task.Delay(800);
        await Feed("race-lobby-plain.png");
        Assert.Contains(new ScreenPoint(990, 675), device.Presses);
        await Feed("race-running.png");
        await Feed("../race-152/end-51-place.png");
        Assert.Equal(2, settlements);
        Assert.Equal(2, progress.Completed);

        async Task Feed(string name)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Shots, name));
            var pixels = SimulationReplay.ToCapture(image);
            for (int i = 0; i < 3; i++)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                race.Recognize(stamp, pixels);
                race.Decide(stamp, touch);
                await Task.Delay(65);
            }
        }
    }

    [LocalReplay("spring-cave-above.png", "spring-cave-airborne.png", "spring-cave-blocked.png",
        "spring-cave-approach.png", "spring-cave-c.png", "spring-bamboo-near.png",
        "spring-bamboo-b.png", "spring-bamboo-exit.png", "race-running.png",
        "spring-bamboo-delayed.png", "spring-bamboo-back-wall.png")]
    public async Task WallSpringsWalkWithoutAnyInputThenResumeSkating()
    {
        await using var ocr = new OcrQueue(Assets);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        var messages = new List<string>();
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited",
            clock: () => new DateTimeOffset(2026, 12, 19, 12, 33, 0, TimeSpan.FromHours(8)), report: messages.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        await Feed("race-running.png", 4);
        Assert.Contains(device.Presses, Movement);
        await Feed("spring-cave-above.png", 2);
        int before = device.Presses.Count;
        await Feed("spring-cave-airborne.png", 4);
        Assert.Empty(device.Presses.Skip(before));
        await Feed("spring-cave-approach.png", 2);
        await Feed("spring-cave-c.png", 6);
        await Feed("spring-cave-blocked.png", 5);
        Assert.Empty(device.Presses.Skip(before));
        await Feed("spring-bamboo-near.png", 3);
        await Feed("spring-bamboo-delayed.png", 6);
        Assert.Empty(device.Presses.Skip(before));
        await Feed("spring-bamboo-b.png", 4);
        await Feed("spring-bamboo-back-wall.png", 6);
        Assert.Empty(device.Presses.Skip(before));
        Assert.Contains(messages, m => m.Contains("洞窟") && m.Contains("弹簧"));
        Assert.Contains(messages, m => m.Contains("竹林") && m.Contains("弹簧"));
        await Feed("spring-bamboo-exit.png", 8);
        Assert.Contains(device.Presses.Skip(before), Movement);
        Assert.Contains(device.Presses.Skip(before), p => p.Y == 630 && p.X is 520 or 635 or 740);

        static bool Movement(ScreenPoint p) => p.X is 190 or 1090;

        async Task Feed(string name, int count)
        {
            using var shot = Cv2.ImRead(Path.Combine(Root!, Shots, name));
            var pixels = SimulationReplay.ToCapture(shot);
            for (int i = 0; i < count; i++)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                race.Recognize(stamp, pixels);
                race.Decide(stamp, touch);
                await Task.Delay(100);
            }
        }
    }

    [Fact]
    public void OnlyTheMarkedSectionsOnTheirOwnMapsUseTheSprings()
    {
        // At the same progress the step can be ahead of us, or already underfoot.
        Check(SpringSection.None, "cave-cliff", "cave-climbing", "cave-blocked", "ocean-arrow", "blue-slope");
        Check(SpringSection.Cave, "cave-above", "cave-airborne", "cave-at-top", "cave-missed",
            "cave-early", "cave-crest", "cave-passed");
        Check(SpringSection.Cave, "cave-approach", "cave-a", "cave-b", "cave-c",
            "cave-launch", "cave-high", "cave-wall");
        Check(SpringSection.BambooFirst, "bamboo-approach", "bamboo-near", "bamboo-a", "bamboo-top");
        Check(SpringSection.BambooLast, "bamboo-b", "bamboo-launch", "bamboo-earlier");
        Check(SpringSection.None, "bamboo-exit", "bamboo-flock", "cave-step", "cave-black",
            "mountain-early", "mountain-late", "mountain-rings");

        static void Check(SpringSection expected, params string[] frames)
        {
            foreach (var name in frames)
            {
                using var rgba = TestFrames.ReadSpring(name);
                var actual = RaceSprings.Read(rgba);
                Assert.True(expected == actual, $"{name}: expected {expected}, got {actual}");
            }
        }
    }

    [Fact]
    public void BambooWalkContinuesWhileTheWallStillBlocksTheSpring()
    {
        // With a slow debuff the marker can advance past the usual launch point
        // before the runner reaches the pad. Release as soon as the wall clears.
        var first = SpringSection.BambooFirst;
        var last = SpringSection.BambooLast;
        Assert.Equal(first, Read("slow", first));
        Assert.Equal(first, Read("delayed", first));
        Assert.Equal(first, Read("ability", first));
        Assert.Equal(first, Read("up", first));
        Assert.Equal(SpringSection.None, Read("on-top", first));
        Assert.Equal(last, Read("back-wall", last));
        Assert.Equal(SpringSection.None, Read("back-clear", last));
        Assert.Equal(SpringSection.None, Read("delayed", SpringSection.None));
        Assert.Equal(SpringSection.None, Read("delayed", last));
        Assert.Equal(SpringSection.None, Read("back-wall", first));

        static SpringSection Read(string name, SpringSection current)
        {
            using var rgba = TestFrames.ReadSpring($"bamboo-{name}");
            return RaceSprings.Read(rgba, current);
        }
    }

    [Theory]
    [InlineData(711, 714, true)]
    [InlineData(731, 733, false)]
    public void OnlyAnActiveBambooWallCanExtendTheWalk(int marker, int pastWall, bool first)
    {
        var current = first ? SpringSection.BambooFirst : SpringSection.BambooLast;
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(80, 174, 107, 255));
        DrawPointer(marker);
        Assert.Equal(SpringSection.None, RaceSprings.Read(hud, current));
        Cv2.Rectangle(hud, new Rect(900, 0, 350, 510), Scalar.Black, -1);
        Assert.Equal(SpringSection.None, RaceSprings.Read(hud));
        Assert.Equal(current, RaceSprings.Read(hud, current));
        DrawPointer(pastWall);
        Assert.Equal(SpringSection.None, RaceSprings.Read(hud, current));

        void DrawPointer(int x)
        {
            var blue = new Scalar(47, 82, 163, 255);
            Cv2.Rectangle(hud, new Rect(680, 35, 85, 25), Scalar.Black, -1);
            Cv2.Rectangle(hud, new Rect(x - 21, 35, 43, 9), blue, -1);
            Cv2.FillConvexPoly(hud, [new(x - 10, 44), new(x + 10, 44), new(x, 59)], blue);
        }
    }

    [Fact]
    public void SmokeDecisionStillNeedsMoreThan45PercentOnTheOriginalGrid()
    {
        using var storage = new Mat(720, 1302, MatType.CV_8UC4, Scalar.Black);
        using var image = storage.SubMat(new Rect(11, 0, 1280, 720));
        const int columns = 175, last = 95 * columns * 45 / 100;
        for (int i = 0; i < last; i++)
            image.Set(200 + i / columns * 4, 300 + i % columns * 4, new Vec4b(46, 63, 50, 255));
        Assert.False(WeekendVision.Smoke(image));
        foreach (var (pixel, smoke) in new (Vec4b, bool)[]
        {
            (new(45, 45, 45, 255), false), (new(230, 225, 220, 255), false),
            (new(120, 138, 137, 255), false), (new(229, 212, 215, 255), true)
        })
        {
            image.Set(200 + last / columns * 4, 300 + last % columns * 4, pixel);
            Assert.Equal(smoke, WeekendVision.Smoke(image));
        }
    }

    private const string Mountain = "../race-152/needle-";

    [LocalReplay(Mountain + "first.png", Mountain + "row.png", Mountain + "final.png",
        Mountain + "other.png", Mountain + "exit.png")]
    public async Task KeepJumpingWithoutDroppingOntoTheMountainNeedles()
    {
        foreach (var name in new[] { "first", "row", "final", "other", "exit" })
        {
            using var shot = Load(name);
            using var rgba = shot.CvtColor(ColorConversionCodes.BGR2RGBA);
            int x = RaceSprings.ProgressX(rgba);
            Assert.Equal(name is "first" or "row" or "final", RaceAvoidance.HasMountainNeedles(rgba, x));
            Assert.False(RaceAvoidance.HasMountainNeedles(rgba, 0));
            Assert.False(RaceAvoidance.HasMountainNeedles(rgba, 710));
        }

        await CheckJumpOnly([Mountain + "row"], Mountain + "exit", "连续尖刺");

        static Mat Load(string part) => Cv2.ImRead(Path.Combine(Root!, Shots, Mountain + part + ".png"));
    }

    private const string Cave = "../race-152/blade-";
    private const string Board = "../race-152/board-";

    [LocalReplay(Cave + "before.png", Cave + "29-early.png", Cave + "29-second.png",
        Cave + "29-near.png", Cave + "29-after.png")]
    public async Task LeaveTheLastCaveSpringOnSightOfBladesAndJumpAllThreeRows()
    {
        await CheckJumpOnly([Cave + "29-early", Cave + "29-second", Cave + "29-near"],
            Cave + "29-after", "洞窟刀刺", Cave + "before");
    }

    [LocalReplay(Board + "154319-364.png", Board + "154320-975.png", Board + "154328-242.png")]
    public async Task NeverScheduleTheDownFlipOnARiddenBoard()
    {
        await CheckJumpOnly([Board + "154319-364", Board + "154320-975"],
            Board + "154328-242", "骑乘滑板");
    }

    private static async Task CheckJumpOnly(string[] hazards, string exit, string cue, string? approach = null)
    {
        static byte[] Capture(string file)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Shots, file + ".png"));
            return SimulationReplay.ToCapture(image);
        }

        var groups = hazards.Select(Capture).ToArray();
        var flat = Capture(exit);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var model = await WeekendModel.Open(Path.Combine(Assets, "weekend-matcher"), offlineCpu: true);
        var log = new List<string>();
        using var race = new WeekendRace(Assets, ocr, model, "multiplayer", "unlimited",
            clock: () => new DateTimeOffset(2026, 12, 19, 14, 58, 58, TimeSpan.FromHours(8)), report: log.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        if (approach is not null)
        {
            var waiting = Capture(approach);
            for (int i = 0; i < 5; i++) await Pump(waiting);
            Assert.DoesNotContain(device.Presses, point => point.X is 1090 or 190);
            Assert.DoesNotContain(log, message => message.Contains(cue));
        }
        foreach (var pixels in groups)
        {
            // A delayed observation may arrive after the 350 ms tail. It
            // cannot cancel a ride or cause a second start on the next frame.
            if (cue == "骑乘滑板" && pixels != groups[0])
            {
                await Task.Delay(380);
                Assert.True(touch.TryStamp(++seq, out var stamp));
                var late = stamp with { CapturedAt = stamp.CapturedAt - Qpc.Milliseconds(300) };
                race.Recognize(late, pixels);
                race.Decide(late, touch);
            }
            int count = device.Presses.Count;
            for (int i = 0; i < 10; i++) await Pump(pixels);
            Assert.Contains(device.Presses.Skip(count), point => point.X == 1090);
            Assert.DoesNotContain(device.Presses, point => point.X == 190);
            if (cue == "洞窟刀刺")
                Assert.Equal(2, device.Presses.Skip(count).Count(point => point.X == 1090));
        }
        Assert.Single(log, message => message.Contains(cue));
        int before = device.Presses.Count;
        for (int i = 0; i < 12; i++) await Pump(flat);
        Assert.Contains(device.Presses.Skip(before), point => point.X == 190);

        async Task Pump(byte[] input)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            race.Recognize(stamp, input);
            race.Decide(stamp, touch);
            await Task.Delay(85);
        }
    }

    [Fact]
    public void TheBluePointerAboveTheBarMustHaveATaperedTip()
    {
        using var hud = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(80, 174, 107, 255));
        var blue = new Scalar(47, 82, 163, 255);
        Cv2.Rectangle(hud, new Rect(685, 35, 43, 20), blue, -1);
        Assert.Equal(SpringSection.None, RaceSprings.Read(hud));
        Cv2.Rectangle(hud, new Rect(685, 44, 43, 14), Scalar.Black, -1);
        Assert.Equal(SpringSection.None, RaceSprings.Read(hud));
        Cv2.FillConvexPoly(hud, [new(696, 44), new(716, 44), new(706, 59)], blue);
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Read(hud));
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
        public LocalReplayAttribute(params string[] frames)
        {
            if (Root is not { } root || !File.Exists(Path.Combine(Assets, "weekend-matcher/template-match.onnx")) ||
                new[] { "race-first-guide.png", "race-first-intro.png", "race-lobby-plain.png", "race-lobby-glint.png", "race-lobby-tasks.png" }
                    .Concat(frames)
                    .Any(f => !File.Exists(Path.Combine(root, Shots, f))))
                Skip = "需要 185 周末多人竞速实拍与竞速匹配模型。";
        }
    }
}
