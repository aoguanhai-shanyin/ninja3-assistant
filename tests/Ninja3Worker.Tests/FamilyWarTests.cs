using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyWarTests
{
    [Fact]
    public void TeamLoadingOnlyExtendsTheConfirmedAdmissionAndStillTimesOut()
    {
        static long At(int ms) => Qpc.Milliseconds(ms);
        Assert.True(FamilyWarActivity.PhaseTimedOut(At(47_000), At(1000), 0, At(106_000), false));
        Assert.False(FamilyWarActivity.PhaseTimedOut(At(47_000), At(1000), 0, At(106_000), true));
        Assert.False(FamilyWarActivity.PhaseTimedOut(At(85_000), At(1000), 0, At(106_000), true));
        Assert.True(FamilyWarActivity.PhaseTimedOut(At(106_000), At(1000), 0, At(106_000), true));
        Assert.False(FamilyWarActivity.PhaseTimedOut(At(85_000), At(83_000), 0, 0, false));
        Assert.False(FamilyWarActivity.PhaseTimedOut(At(85_000), At(1000), At(185_000), 0, false));
    }

    [Fact]
    public void OnlyTheRealShurikenLoaderExtendsTeamAdmission()
    {
        foreach (string name in new[] { "200044", "200110" }) Assert.True(Recognize(name), name);
        foreach (string name in new[] { "200135", "200418" }) Assert.False(Recognize(name), name);
        using var blank = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(0));
        Assert.False(FamilyWarScreen.IsTeamLoadingScreen(blank));

        static bool Recognize(string name)
        {
            // Preserve only the original samples of the dark plate, shuriken and caption (steps 15, 2, 2).
            using var rgba = TestFrames.Read("FamilyWarLoading", name, new Rect(50, 65, 1030, 510),
                new Rect(1137, 582, 99, 83), new Rect(1128, 674, 109, 34));
            return FamilyWarScreen.IsTeamLoadingScreen(rgba);
        }
    }

    [FamilyWarTeamReplay]
    public async Task RecreatedTeamActivityRecognizesTheSacredTreeStageOnlyWithParticipationEnabled()
    {
        string root = Repository()!;
        using var bgr = Cv2.ImRead(Path.Combine(root, SacredTreeFrame));
        byte[] pixels = SimulationReplay.ToCapture(bgr);
        string assets = Path.Combine(root, "assets");
        await using var ocr = new OcrQueue(assets);
        foreach (bool participate in new[] { false, true })
        {
            using var war = new FamilyWarActivity(assets, ocr, participate, autoFill: true, _ => { });
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            Assert.Equal(CaptureContext.Work, war.CaptureMode);
            long before = ocr.Submissions;
            long until = Qpc.Now + Qpc.Milliseconds(10_000);
            for (long index = 1; war.CaptureMode == CaptureContext.Work && ocr.Submissions < before + 3 && Qpc.Now < until; index++)
            {
                Assert.True(touch.TryStamp(index, out var frame));
                war.Recognize(frame, pixels);
                war.Decide(frame, touch);
                await Task.Delay(30);
            }
            Assert.True(ocr.Submissions > before);
            Assert.Equal(participate ? CaptureContext.Combat : CaptureContext.Work, war.CaptureMode);
            Assert.False(war.Completion.IsCompleted);
            Assert.Empty(device.Presses);
        }
    }

    private const string LiveWar = "tests/fixtures/evidence/2026-12-19/family-war-152/";

    [LiveFrames("204446-954", "204605-141", "204742-932", "204737-225")]
    public void AClippedChiefRewardNextToBackIsStillClaimableOnTheFollowingTeamCard()
    {
        string root = Repository()!;
        using var screen = new FamilyWarScreen(Path.Combine(root, "assets"));
        foreach (string name in new[] { "204446-954", "204605-141", "204742-932", "204737-225" })
        {
            using var shot = Cv2.ImRead(Path.Combine(root, LiveWar + name + ".png"));
            using var rgba = shot.CvtColor(ColorConversionCodes.BGR2RGBA);
            Assert.True(screen.ReadList(rgba), name);
            var chest = screen.BattlefieldChest();
            if (name == "204737-225") Assert.Null(chest);
            else Assert.Equal(new ScreenPoint(218, 27), chest);
        }
    }

    [LiveFrames("204738-634", "204737-225", "205106-815")]
    public async Task ReturningAcrossAnotherCardDoesNotReopenTheSubmittedTeamScore()
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        await using var ocr = new OcrQueue(assets);
        var notes = new List<string>();
        using var war = new FamilyWarActivity(assets, ocr, true, true, notes.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        byte[] result = Load("204738-634"), moving = Load("204737-225"), team = Load("205106-815");
        long until = Qpc.Now + Qpc.Milliseconds(8_000);
        while (device.UpCount == 0 && Qpc.Now < until) await Pump(result);
        Assert.Equal(new ScreenPoint(53, 48), Assert.Single(device.Presses));
        await Task.Delay(520);
        await Pump(moving);
        for (int i = 0; i < 18; i++) await Pump(team);
        Assert.Single(device.Presses);
        Assert.DoesNotContain(notes, text => text.Contains("成绩提交"));
        Assert.False(war.Completion.IsCompleted);

        byte[] Load(string name)
        {
            using var shot = Cv2.ImRead(Path.Combine(root, LiveWar + name + ".png"));
            return SimulationReplay.ToCapture(shot);
        }

        async Task Pump(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            war.Recognize(stamp, pixels);
            war.Decide(stamp, touch);
            await Task.Delay(50);
        }
    }

    [LiveFrames("205256-154", "205256-756")]
    public async Task AScrollingAceEntryIsOnlyTappedAtItsStablePosition()
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        await using var ocr = new OcrQueue(assets);
        using var war = new FamilyWarActivity(assets, ocr, true, true, _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        await Read("205256-154");
        await Read("205256-756");
        Assert.Empty(device.Presses);
        await Read("205256-756");
        Assert.Equal(new ScreenPoint(640, 439), Assert.Single(device.Presses));

        async Task Read(string name)
        {
            using var shot = Cv2.ImRead(Path.Combine(root, LiveWar + name + ".png"));
            Assert.True(touch.TryStamp(++seq, out var stamp));
            war.Recognize(stamp, SimulationReplay.ToCapture(shot));
            war.Decide(stamp, touch);
            await Task.Delay(110);
        }
    }

    [LiveFrames("211038-846")]
    public async Task ClaimingTheMatchRewardStillRequiresCheckingTheLastBattleCard()
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        await using var ocr = new OcrQueue(assets);
        using var war = new FamilyWarActivity(assets, ocr, true, true, _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var image = Cv2.ImRead(Path.Combine(root, LiveWar + "211038-846.png"));
        var pixels = SimulationReplay.ToCapture(image);
        long until = Qpc.Now + Qpc.Milliseconds(8_000);
        for (long i = 1; device.UpCount == 0 && Qpc.Now < until; i++)
        {
            Assert.True(touch.TryStamp(i, out var frame));
            war.Recognize(frame, pixels);
            war.Decide(frame, touch);
            await Task.Delay(50);
        }
        Assert.NotEmpty(device.Presses);
        Assert.Equal(new ScreenPoint(985, 520), device.Presses.First());
        Assert.Equal(new ScreenPoint(985, 165), device.LastPoint);
        Assert.False(war.Completion.IsCompleted);
    }

    [LiveFrames("200017-003", "200018-245", "200020-248")]
    public async Task SubmittedTeamJoinWaitsForTheBusyIndicatorToClearBeforeOneRetry()
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        var ready = Load("200017-003");
        var busy = Load("200018-245");
        var stillBusy = Load("200020-248");
        await using var ocr = new OcrQueue(assets);
        using var war = new FamilyWarActivity(assets, ocr, true, true, _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        await WaitForPress(1);
        await Hold(busy, 2_300);
        await Hold(stillBusy, 2_800);
        Assert.Single(device.Presses);
        await WaitForPress(2);
        await Hold(ready, 4_500);
        Assert.Equal(2, device.Presses.Count);
        Assert.False(war.Completion.IsCompleted);

        byte[] Load(string name)
        {
            using var shot = Cv2.ImRead(Path.Combine(root, LiveWar + name + ".png"));
            return SimulationReplay.ToCapture(shot);
        }

        async Task WaitForPress(int count)
        {
            long until = Qpc.Now + Qpc.Milliseconds(10_000);
            while (device.Presses.Count < count && Qpc.Now < until) await Pump(ready);
            Assert.Equal(count, device.Presses.Count);
            Assert.InRange(device.LastPoint.X, 866, 889);
            Assert.InRange(device.LastPoint.Y, 661, 685);
        }

        async Task Hold(byte[] pixels, int milliseconds)
        {
            long until = Qpc.Now + Qpc.Milliseconds(milliseconds);
            while (Qpc.Now < until) await Pump(pixels);
        }

        async Task Pump(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            war.Recognize(stamp, pixels);
            war.Decide(stamp, touch);
            await Task.Delay(55);
        }
    }

    [LiveFrames("201034-712", "201035-941", "201037-771", "201040-206", "201400-033")]
    public async Task ActiveBattleAtTheTopEdgeStopsTheReturnSwipeBeforeTheScoreboard()
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        await using var ocr = new OcrQueue(assets);
        using var war = new FamilyWarActivity(assets, ocr, true, true, _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;

        // A camera move during OCR must not leave only the stationary "below" hint actionable.
        await Read("201034-712", 1);
        await Read("201035-941", 2);
        Assert.Empty(device.Presses);
        // A real hint above the lower card still warrants a swipe back to the earlier battle.
        await Read("201037-771", 1, untilRelease: true);
        Assert.Equal(new ScreenPoint(989, 260), device.Presses.First());
        Assert.Equal(new ScreenPoint(989, 607), device.LastPoint);
        await Read("201040-206", 2);
        await Read("201400-033", 2);
        Assert.Equal(1, device.UpCount);
        Assert.False(war.Completion.IsCompleted);

        async Task Read(string name, int requests, bool untilRelease = false)
        {
            using var shot = Cv2.ImRead(Path.Combine(root, LiveWar + name + ".png"));
            var pixels = SimulationReplay.ToCapture(shot);
            long expected = ocr.Submissions + requests;
            long deadline = Qpc.Now + Qpc.Milliseconds(12_000);
            bool Done() => untilRelease ? device.UpCount > 0 : ocr.Submissions >= expected;
            while (!Done() && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                war.Recognize(stamp, pixels);
                war.Decide(stamp, touch);
                await Task.Delay(50);
            }
            Assert.True(Done(), name);
        }
    }

    [LiveFrames("203251-047", "203303-865")]
    public void EmptyChiefAtTheJoinBetweenSearchBandsStillRequiresAllThreeEmptySlots()
    {
        var root = Repository()!;
        using var war = new FamilyWarScreen(Path.Combine(root, "assets"));
        using var available = Frame("203251-047");
        using var occupied = Frame("203303-865");
        Assert.True(war.ReadList(available));
        var entry = war.VacantPreparation();
        Assert.True(entry.HasValue);
        Assert.Equal(3, entry.Value.Slots);
        Assert.Equal(new ScreenPoint(640, 463), entry.Value.Button);
        Assert.True(war.ReadList(occupied));
        Assert.Null(war.VacantPreparation());

        Mat Frame(string name)
        {
            using var shot = Cv2.ImRead(Path.Combine(root, LiveWar + name + ".png"));
            return shot.CvtColor(ColorConversionCodes.BGR2RGBA);
        }
    }

    [LiveFrames("202114-942", "202132-048", "202151-004")]
    public async Task AnotherPlayerInTheFirstDeputyRoomFreesTheRemainingLockTimeForTheSecondRoom()
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        await using var ocr = new OcrQueue(assets);
        var notes = new List<string>();
        using var war = new FamilyWarActivity(assets, ocr, true, true, notes.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        long before = ocr.Submissions;
        await Until("202114-942", () => ocr.Submissions >= before + 2);
        Assert.Empty(device.Presses);
        await Until("202132-048", () => device.UpCount >= 1);
        Assert.Equal(new ScreenPoint(54, 48), Assert.Single(device.Presses));
        await Until("202151-004", () => device.UpCount >= 2);
        Assert.Equal(new ScreenPoint(989, 607), device.Presses.Skip(1).First());
        Assert.Equal(new ScreenPoint(989, 260), device.LastPoint);
        Assert.DoesNotContain(notes, message => message.Contains("已点击空位"));
        Assert.False(war.Completion.IsCompleted);

        async Task Until(string name, Func<bool> reached)
        {
            using var shot = Cv2.ImRead(Path.Combine(root, LiveWar + name + ".png"));
            byte[] pixels = SimulationReplay.ToCapture(shot);
            long deadline = Qpc.Now + Qpc.Milliseconds(8_000);
            while (!reached() && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                war.Recognize(stamp, pixels);
                war.Decide(stamp, touch);
                await Task.Delay(50);
            }
            Assert.True(reached(), $"{name}: {string.Join(" / ", notes)}");
        }
    }

    private static readonly ReplayStep[] EndRewards =
    [
        new("211035-546", 689, 473, 16),
        new("211037-423", 638, 645, 12),
        new("211038-846", 985, 520, SwipeEnd: new(985, 165)),
        new("211649-735", 989, 607, SwipeEnd: new(989, 260)),
        new("211653-478", 989, 607, SwipeEnd: new(989, 260)),
        new("211657-701", 989, 607, SwipeEnd: new(989, 260)),
        new("211701-446", 989, 607, SwipeEnd: new(989, 260)),
        new("211704-735", 989, 607, SwipeEnd: new(989, 260)),
        new("211708-476", 989, 607, SwipeEnd: new(989, 260)),
        new("211712-720", 989, 607, SwipeEnd: new(989, 260)),
        new("211715-534", 344, 588, 12),
        new("211717-413", 638, 645, 12),
        new("211718-356", 65, 53),
        new("211721-636", 65, 67),
        new("211724-457", 90, 65, 12),
        new("211726-814")
    ];

    [EndRewardsReplay]
    public Task BothMatchAndFinalBattleRewardsAreConfirmedOnceBeforeReturningHome() =>
        ReplayEndRewards(new FamilyWarProgress());

    [EndRewardsReplay]
    public async Task ANewReaderFinishesWithConfirmedResultsFromBeforeTheRetry()
    {
        var progress = new FamilyWarProgress();
        var day = new DateOnly(2026, 12, 20);
        progress.ResetForDay(day);
        progress.ConfirmTeamResult();
        progress.ConfirmChest("参与");
        for (int i = 0; i < 7; i++) progress.ConfirmChest("战场");
        progress.ConfirmChest(null);
        progress.ResetForDay(day);
        string result = await ReplayEndRewards(progress);
        Assert.Contains("提交团队战成绩 1 次", result);
        Assert.Contains("战场箱子累计领取 8 个", result);
        Assert.Contains("参与箱子已领取", result);
    }

    [Fact]
    public void OnlyConfirmedWarResultsSurviveSameDayRetries()
    {
        var progress = new FamilyWarProgress();
        var day = new DateOnly(2026, 12, 19);
        progress.ResetForDay(day);
        progress.ConfirmTeamResult();
        progress.ConfirmChest("参与");
        progress.ConfirmChest("战场");
        progress.ConfirmChest(null);
        progress.ResetForDay(day);
        Assert.Equal(1, progress.TeamRuns);
        Assert.Equal(1, progress.BattleChests);
        Assert.True(progress.ParticipationClaimed);
        Assert.False(progress.EndClaimed);
        progress.ConfirmChest("结束");
        progress.ResetForDay(day);
        Assert.True(progress.EndClaimed);
        progress.ResetForDay(day.AddDays(1));
        Assert.Equal(0, progress.TeamRuns);
        Assert.Equal(0, progress.BattleChests);
        Assert.False(progress.ParticipationClaimed);
        Assert.False(progress.EndClaimed);
    }

    private static async Task<string> ReplayEndRewards(FamilyWarProgress progress)
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        var frames = EndRewards.Select(step =>
        {
            using var shot = Cv2.ImRead(Path.Combine(root, LiveWar + step.File + ".png"));
            return SimulationReplay.ToCapture(shot);
        }).ToArray();
        var device = new ReplayDevice(EndRewards, frames);
        var notes = new List<string>();
        await using var ocr = new OcrQueue(assets);
        int before = progress.BattleChests;
        using var war = new FamilyWarActivity(assets, ocr, true, true, notes.Add, progress);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        for (int i = 0; i < frames.Length; i++)
        {
            Assert.False(war.Completion.IsCompleted);
            long until = Qpc.Now + Qpc.Milliseconds(9_000);
            while (device.Index == i && touch.Fault is null && !war.Completion.IsCompleted && Qpc.Now < until)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                war.Recognize(stamp, frames[i]);
                war.Decide(stamp, touch);
                await Task.Delay(55);
            }
            Assert.Null(touch.Fault);
            if (i < frames.Length - 1)
                Assert.True(device.Index == i + 1, EndRewards[i].File);
        }
        Assert.True(war.Completion.IsCompletedSuccessfully);
        Assert.Single(notes, text => text.Contains("已确认领取结束箱子"));
        Assert.Single(notes, text => text.Contains("已确认领取战场箱子"));
        Assert.Equal(before + 1, progress.BattleChests);
        Assert.Contains($"战场箱子累计领取 {before + 1} 个", war.CompletionStatus);
        Assert.Contains("结束箱子已领取", war.CompletionStatus);
        return war.CompletionStatus;
    }

    private sealed class EndRewardsReplayAttribute : FactAttribute
    {
        public EndRewardsReplayAttribute()
        {
            if (!HasLiveFrames(EndRewards.Select(step => step.File)))
                Skip = "需要本机家族战结算、头目箱子及返回主页实拍。";
        }
    }

    private static bool HasLiveFrames(IEnumerable<string> names) =>
        Repository() is { } root && File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")) &&
        File.Exists(Path.Combine(root, "assets/family-war/remaining.png")) &&
        names.All(name => File.Exists(Path.Combine(root, LiveWar + name + ".png")));

    private sealed class LiveFramesAttribute : FactAttribute
    {
        public LiveFramesAttribute(params string[] names)
        {
            if (!HasLiveFrames(names)) Skip = "需要本机家族战实拍及识别资源。";
        }
    }

    private const string Ace = "tests/fixtures/evidence/2026-12-13/family-war-152/";

    [AceVacancyReplay]
    public async Task OnlyAnOccupiedFirstAceRoomHasAnotherRoomToCheck()
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        using var header = Cv2.ImRead(Path.Combine(root, Ace + "205259.jpg"));
        using var first = new Mat(header, new Rect(710, 559, 23, 35));
        await using var ocr = new OcrQueue(assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var war = new FamilyWarActivity(assets, ocr, true, true, _ => { });
        long seq = 0;

        // The recorded room is numbered 2. Substitute only the first-room digit from the real list.
        await Read("lock-205445_214544", false, false);
        await Read("205355", true, false);
        Assert.Empty(device.Presses);
        await Read("lock-205445_214544", true, true);
        Assert.Equal(new ScreenPoint(54, 48), Assert.Single(device.Presses));

        async Task Read(string name, bool firstRoom, bool expectExit)
        {
            using var shot = Cv2.ImRead(Path.Combine(root, Ace + name + ".jpg"));
            if (firstRoom)
            {
                using var number = new Mat(shot, new Rect(710, 108, 23, 35));
                first.CopyTo(number);
            }
            var pixels = SimulationReplay.ToCapture(shot);
            long goal = ocr.Submissions + 3;
            long until = Qpc.Now + Qpc.Milliseconds(8_000);
            bool Done() => expectExit ? device.UpCount > 0 : ocr.Submissions >= goal;
            while (!Done() && Qpc.Now < until)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                war.Recognize(stamp, pixels);
                war.Decide(stamp, touch);
                await Task.Delay(50);
            }
            Assert.True(Done(), name);
        }
    }

    private sealed class AceVacancyReplayAttribute : FactAttribute
    {
        public AceVacancyReplayAttribute()
        {
            string[] names = ["205259", "205355", "lock-205445_214544"];
            if (Repository() is not { } root || !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")) ||
                !File.Exists(Path.Combine(root, "assets/family-war/remaining.png")) ||
                names.Any(name => !File.Exists(Path.Combine(root, Ace + name + ".jpg"))))
                Skip = "需要本地王牌对战实拍及识别资源。";
        }
    }

    private const string Team = "tests/fixtures/evidence/2026-12-06/family-war-152-live/";
    private const string WarHome = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/152-home.png";
    private const string WarList = "tests/fixtures/experiments/2026-11-29/family-war-live/152-20-07-43-888.png";
    private const string Pet = "tests/fixtures/evidence/2026-12-19/race-152/pet-";
    private const string PressedReward = Pet + "reward.png";
    private static readonly ReplayStep[] PatrolHandoff =
    [
        new(WarHome, 141, 453, 18), new(Team + "team-join.png", 876, 674, 20),
        new(Team + "team-relay.png", 640, 702, 10), new(Team + "team-result.png", 640, 642, 10),
        new(Team + "team-submitted.png", 53, 48, 10), new(WarList, 65, 53),
        new(Pet + "home.png", 140, 287), new(Pet + "ready.png", 1042, 671, 12),
        new(Pet + "reward-visible.png", 637, 646), new(Pet + "idle.png", 1051, 673, 12),
        new(Pet + "top.png", 620, 530, SwipeEnd: new(620, 230)), new(Pet + "lake.png", 620, 253),
        new(Pet + "selected.png", 1120, 649), new(Pet + "running.png", 69, 50),
        new(WarHome, 141, 453, 18), new(Team + "team-join.png", 876, 674, 20),
        new(Team + "team-result.png", 640, 642, 10), new(Team + "team-submitted.png", 53, 48, 10),
        new(WarList)
    ];

    [PatrolHandoffReplay]
    public async Task PatrolDueDuringATeamRunWaitsForSubmissionAndResumesTheSameWar()
    {
        string root = Repository()!, assets = Path.Combine(root, "assets");
        var frames = PatrolHandoff.Select(step =>
        {
            using var shot = Cv2.ImRead(Path.Combine(root, step.File));
            return SimulationReplay.ToCapture(shot);
        }).ToArray();
        using var pressed = Cv2.ImRead(Path.Combine(root, PressedReward));
        var pressedFrame = SimulationReplay.ToCapture(pressed);
        var device = new ReplayDevice(PatrolHandoff, frames);
        var notes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var start = new DateTimeOffset(2026, 12, 19, 20, 56, 0, TimeSpan.FromHours(8));
        var now = start;
        int warStarts = 0, petStarts = 0, paid = 0;
        bool parkedAtSave = false;
        DateTimeOffset? nextPatrol = null;
        await using var ocr = new OcrQueue(assets);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var daily = new DailySequence(notes.Enqueue, clock: () => now,
            navigation: new TaskMenuNavigation(assets, ocr), stayOnline: true);
        FamilyWarActivity? war = null;
        daily.AddLongRunning("家族战", () =>
        {
            warStarts++;
            war = new FamilyWarActivity(assets, ocr, true, true, notes.Enqueue);
            return new(war, war, war.Completion, () => notes.Enqueue("war ended"));
        }, recheckAt: start);
        daily.Add("通灵兽巡逻", () =>
        {
            petStarts++;
            var pet = new PetPatrol(assets, ocr, "exp", materialsLeft: 2);
            return new(pet, pet, pet.Completion, () =>
            {
                parkedAtSave = war?.Parked == true;
                paid += pet.UsedMaterials;
                // The patrol reads its countdown against UTC. Project that duration onto the simulated scheduler.
                nextPatrol = now + (pet.RecheckAt - DateTimeOffset.UtcNow);
            }, () => nextPatrol);
        }, recheckAt: start.AddMinutes(1), periodic: true);

        long sequence = 0;
        for (int i = 0; i < PatrolHandoff.Length - 1; i++)
        {
            var step = PatrolHandoff[i];
            if (step.File == Team + "team-relay.png") now = start.AddMinutes(1);
            // At release the reward button is compressed. It is a transition, not a second request to confirm.
            if (step.File == Pet + "idle.png") await Pump(pressedFrame);
            long until = Qpc.Now + Qpc.Milliseconds(15_000);
            while (device.Index == i && touch.Fault is null && !daily.Completion.IsCompleted && Qpc.Now < until)
                await Pump(frames[i]);
            Assert.Null(touch.Fault);
            Assert.True(device.Index == i + 1, $"{step.File}: {string.Join(" / ", notes)}");
        }
        Assert.Equal(1, warStarts);
        Assert.Equal(1, petStarts);
        Assert.True(parkedAtSave);
        Assert.Equal(2, paid);
        Assert.True(nextPatrol > now.AddMinutes(115) && nextPatrol < now.AddMinutes(125));
        Assert.Single(notes, message => message.Contains("家族战已交接"));
        Assert.Single(notes, message => message.Contains("成绩提交，本场累计 1 次"));
        Assert.Single(notes, message => message.Contains("成绩提交，本场累计 2 次"));
        Assert.Equal(2, notes.Count(message => message.Contains("成绩提交，本场累计")));
        Assert.False(war!.Parked);
        Assert.False(war.Completion.IsCompleted);

        async Task Pump(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            daily.Recognize(stamp, pixels);
            daily.Decide(stamp, touch);
            await Task.Delay(40);
        }
    }

    private sealed class PatrolHandoffReplayAttribute : FactAttribute
    {
        public PatrolHandoffReplayAttribute()
        {
            if (Repository() is not { } root || !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")) ||
                !File.Exists(Path.Combine(root, "assets/family-war/remaining.png")) ||
                !File.Exists(Path.Combine(root, PressedReward)) ||
                PatrolHandoff.Any(step => !File.Exists(Path.Combine(root, step.File))))
                Skip = "需要家族战、通灵兽巡逻实拍和本地识别资源。";
        }
    }

    private const string SacredTreeFrame = "tests/fixtures/evidence/2026-12-13/family-war-152/205026.jpg";
    private sealed class FamilyWarTeamReplayAttribute : FactAttribute
    {
        public FamilyWarTeamReplayAttribute()
        {
            if (Repository() is not { } root || !File.Exists(Path.Combine(root, SacredTreeFrame)) ||
                !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")) ||
                !File.Exists(Path.Combine(root, "assets/family-war/remaining.png")))
                Skip = "需要本地家族战拯救神木实拍、家族战模板与 OCR 模型。";
        }
    }

    private static string? Repository()
    {
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
            if (File.Exists(Path.Combine(root.FullName, "worker/Ninja3Worker.csproj"))) return root.FullName;
        return null;
    }

    [Theory]
    [InlineData(true, true, true, false, false)]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, false, false, true)]
    public void FinalCardAloneCannotCompleteRewardCollection(bool head, bool settled, bool collect, bool claimed, bool complete)
    {
        Assert.Equal(complete, FamilyWarActivity.CanFinishSettlement(head, settled, collect, claimed));
    }

    [Fact]
    public void HeadRewardsMustStayClearBeforeCompletion()
    {
        long clearAt = 0, now = Qpc.Now;
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(false, now, ref clearAt));
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(true, now, ref clearAt));
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(false, now + Qpc.Milliseconds(600), ref clearAt));
        long confirmed = now + Qpc.Milliseconds(1_200);
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(true, confirmed, ref clearAt));
        Assert.True(FamilyWarActivity.ConfirmHeadRewards(true, confirmed + Qpc.Milliseconds(1_200), ref clearAt));
    }

    [Theory]
    [InlineData(14, 289, true, true)]
    [InlineData(14, 289, false, false)]
    [InlineData(29, 289, true, true)]
    [InlineData(187, 289, true, true)]
    [InlineData(29, 289, false, false)]
    [InlineData(29, 490, true, false)]
    public void BattlefieldChestAcceptsOnlyTheVerifiedTimerPlacement(int y, int x, bool gold, bool found)
    {
        var folder = Directory.CreateTempSubdirectory("ninja3-war-chest-");
        string assets = Path.Combine(folder.FullName, "family-war");
        Directory.CreateDirectory(assets);
        try
        {
            using var timer = new Mat(26, 113, MatType.CV_8UC1, Scalar.All(215));
            Cv2.PutText(timer, "04:01", new(8, 20), HersheyFonts.HersheySimplex, .56, Scalar.All(32), 2);
            foreach (string name in new[] {"list-back", "list-flag", "all-join", "enter", "battle-chest",
                "empty-slot", "preparation", "single-format", "lock-title", "lock-window", "join-slot"})
            {
                using var unused = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
                Cv2.ImWrite(Path.Combine(assets, name + ".png"), unused);
            }
            Cv2.ImWrite(Path.Combine(assets, "remaining.png"), timer);
            using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(20));
            using (var destination = new Mat(rgba, new Rect(x, y, timer.Width, timer.Height)))
                Cv2.CvtColor(timer, destination, ColorConversionCodes.GRAY2RGBA);
            if (gold)
            {
                rgba.Set(y + 22, x + 121, new Vec4b(245, 208, 64, 255));
                rgba.Set(y + 18, x - 131, new Vec4b(245, 208, 64, 255));
            }
            using var screen = new FamilyWarScreen(folder.FullName);
            screen.ReadList(rgba);
            var chest = screen.BattlefieldChest();
            Assert.Equal(found, chest.HasValue);
            if (found) Assert.Equal(new ScreenPoint(y < 70 ? x + 56 - 126 : x + 56, y + 13), chest!.Value);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(assets)) File.Delete(file);
            Directory.Delete(assets);
            folder.Delete();
        }
    }
}
