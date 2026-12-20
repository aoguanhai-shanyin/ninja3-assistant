using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyAbyssFridayRoomTests
{
    private const string Friday = "tests/fixtures/evidence/2026-12-18/family-abyss-152/";

    [LocalFriday("204323-331", "202226-041", "202232-658", "202234-850")]
    public async Task NoAttemptsReturnsHomeBeforeReleasingTheNextTask()
    {
        await using var ocr = new OcrQueue(Path.Combine(Repository!, "assets"));
        using var flow = Challenge(ocr);
        await FollowRoute(flow, flow.Completion, ("204323-331", new(47, 45)), ("202226-041", new(52, 56)),
            ("202232-658", new(90, 65)), ("202234-850", null));
        Assert.True(flow.Completion.IsCompletedSuccessfully);
    }

    [LocalFriday("205340-555", "202232-658", "202226-041", "202234-850")]
    public async Task FridayChallengeSignLetsPreparationReadTheClosedDungeonAndDefer()
    {
        string assets = Path.Combine(Repository!, "assets");
        await using var ocr = new OcrQueue(assets);
        using var flow = new AbyssPreparation(assets, ocr);
        await FollowRoute(flow, flow.Completion, ("205340-555", new(1080, 361)), ("202232-658", new(1141, 435)),
            ("202226-041", new(52, 56)), ("202232-658", new(90, 65)), ("202234-850", null));
        Assert.True(flow.Completion.IsCompleted);
        var deferred = await Assert.ThrowsAsync<ActivityDeferredTodayException>(() => flow.Completion);
        Assert.Contains("本周已结束", deferred.Message);
    }

    private static async Task FollowRoute(IFramePolicy flow, Task completion,
        params (string Name, ScreenPoint? Button)[] route)
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        foreach (var (name, button) in route)
        {
            using var image = Cv2.ImRead(Path.Combine(Repository!, Friday + name + ".png"));
            var pixels = SimulationReplay.ToCapture(image);
            int previous = device.DownCount;
            long end = Qpc.Now + Qpc.Milliseconds(4600);
            while (Qpc.Now < end && !completion.IsCompleted && device.DownCount == previous)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                flow.Recognize(stamp, pixels);
                flow.Decide(stamp, touch);
                await Task.Delay(35);
            }
            if (button is not { } expected)
            {
                Assert.Equal(previous, device.DownCount);
                continue;
            }
            Assert.False(completion.IsCompleted, name);
            Assert.True(device.DownCount == previous + 1, name);
            Assert.Equal(expected, device.LastPoint);
        }
    }

    [LocalFriday("201903-trigger", "201918-437")]
    public async Task CardRewardIsDismissedBeforeCreditingTheTeamSettlement()
    {
        await using var ocr = new OcrQueue(Path.Combine(Repository!, "assets"));
        var results = new List<string>();
        using var flow = Challenge(ocr, results.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        // Use the actual timeout frame. The same animation at a different instant can pass OCR.
        await Feed("201903-trigger", () => device.DownCount > 0);
        Assert.Empty(results);
        var confirm = Assert.Single(device.Presses);
        Assert.InRange(confirm.X, 630, 650);
        Assert.InRange(confirm.Y, 634, 654);
        await Feed("201918-437", () => device.DownCount > 1);
        Assert.InRange(device.LastPoint.Y, 670, 692);
        // A second continue tap may be needed during lag. It must not credit another fight.
        await Feed("201918-437", () => device.DownCount > 2);
        Assert.StartsWith("第45层/", Assert.Single(results));
        Assert.False(flow.Completion.IsCompleted);

        async Task Feed(string name, Func<bool> reached)
        {
            using var image = Cv2.ImRead(Path.Combine(Repository!, Friday + name + ".png"));
            byte[] pixels = SimulationReplay.ToCapture(image);
            long end = Qpc.Now + Qpc.Milliseconds(4600);
            while (Qpc.Now < end && !reached())
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                flow.Recognize(stamp, pixels);
                flow.Decide(stamp, touch);
                await Task.Delay(50);
            }
            Assert.True(reached(), name);
        }
    }

    [LocalFriday("200031-128", "200356-293", "202805-962")]
    public async Task TeamLoadingBannersDoNotDependOnNamesOrAFullSecondColumn()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var flow = Challenge(ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        foreach (string name in new[] { "200031-128", "200356-293", "202805-962" })
        {
            using var roster = Cv2.ImRead(Path.Combine(Repository!, Friday + name + ".png"));
            Tick(roster, CaptureContext.Combat);
            Cv2.Rectangle(roster, new Rect(650, 90, 630, 540), Scalar.Black, -1);
            Tick(roster, CaptureContext.Combat);
            // Fewer than three loading rows cannot establish a clan roster.
            Cv2.Rectangle(roster, new Rect(0, 310, 1280, 320), Scalar.Black, -1);
            Tick(roster, CaptureContext.Work);
        }
        Assert.Equal(0, device.DownCount);
        Assert.False(flow.Completion.IsCompleted);

        void Tick(Mat image, CaptureContext expected)
        {
            var pixels = SimulationReplay.ToCapture(image);
            Assert.True(touch.TryStamp(++seq, out var stamp));
            flow.Recognize(stamp, pixels);
            flow.Decide(stamp, touch);
            Assert.Equal(expected, flow.CaptureMode);
        }
    }

    [LocalFriday("200304-027", "200003-369", "200313-241")]
    public async Task SlowInventorySwipeWaitsForPurpleCardsBeforeReversing()
    {
        await using var ocr = new OcrQueue(Path.Combine(Repository!, "assets"));
        using var flow = Challenge(ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        using var room = Cv2.ImRead(Path.Combine(Repository!, Friday + "200304-027.png"));
        using var panel = Cv2.ImRead(Path.Combine(Repository!, Friday + "200003-369.png"));
        using var scrolled = Cv2.ImRead(Path.Combine(Repository!, Friday + "200313-241.png"));
        var old = SimulationReplay.ToCapture(panel);
        // Keep the first round's equipped cards and reveal the purple stock from the next round.
        var strip = new Rect(0, 451, 1280, 269);
        using var from = scrolled.SubMat(strip);
        using var to = panel.SubMat(strip);
        from.CopyTo(to);
        var moved = SimulationReplay.ToCapture(panel);
        await Feed(SimulationReplay.ToCapture(room), 6000, () => device.Presses.Contains(new(895, 666)));
        await Feed(old, 2500, () => device.Presses.Contains(new(1050, 565)));
        await Feed(old, 420);
        await Feed(moved, 1200, () => device.Presses.Contains(new(631, 565)));
        Assert.Single(device.Presses, p => p == new ScreenPoint(250, 565));
        Assert.DoesNotContain(new ScreenPoint(1220, 45), device.Presses);

        async Task Feed(byte[] pixels, int ms, Func<bool>? reached = null)
        {
            long end = Qpc.Now + Qpc.Milliseconds(ms);
            while (Qpc.Now < end && reached?.Invoke() != true)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                flow.Recognize(stamp, pixels);
                flow.Decide(stamp, touch);
                await Task.Delay(20);
            }
            Assert.True(reached?.Invoke() ?? true, string.Join(" | ", device.Presses));
        }
    }

    private static FamilyAbyssChallenge Challenge(OcrQueue ocr, Action<string>? record = null) =>
        new(Path.Combine(Repository!, "assets"), ocr, new(0, 0, 0, 40, "remaining", 1), false,
            _ => { }, () => 0, record ?? (_ => throw new InvalidOperationException("Unexpected settlement")),
            () => new(2026, 12, 18, 20, 3, 0, TimeSpan.FromHours(8)));

    private sealed class LocalFridayAttribute : FactAttribute
    {
        public LocalFridayAttribute(params string[] frames)
        {
            if (Repository is not { } root || !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/rec.onnx")) ||
                frames.Any(name => !File.Exists(Path.Combine(root, Friday + name + ".png"))))
                Skip = "需要 152 的十人加载、配卡实拍和本地识别资源。";
        }
    }

    [LocalAbyssReplay]
    [InlineData("family-abyss-scroll-join")]
    [InlineData("family-abyss-scroll-refresh")]
    [InlineData("family-abyss-scroll-return")]
    [InlineData("family-abyss-scroll-middle")]
    [InlineData("family-abyss-scroll-middle-return")]
    [InlineData("family-abyss-card-friday-room")]
    [InlineData("family-abyss-card-covered-room")]
    [InlineData("family-abyss-kicked-rejoin")]
    [InlineData("family-abyss-team-timeout")]
    [InlineData("family-abyss-kicked-only-team")]
    [InlineData("family-abyss-quiet-room")]
    [InlineData("family-abyss-preparation")]
    [InlineData("family-abyss-card-prestart")]
    [InlineData("family-abyss-card-attempt-drop")]
    [InlineData("family-abyss-card-slow-frames")]
    [InlineData("family-abyss-card-stock-exhausted")]
    public Task FridayRoomInputsMatchRecording(string scenario) =>
        ActivitySettlementReplay.Verify(scenario, Repository!, Path.Combine(Repository!, "assets"));

    [Fact]
    public void QuietRoomFingerprintIgnoresCountdownButNotRoomChanges()
    {
        using var frame = new Mat(new Size(1280, 720), MatType.CV_8UC4, Scalar.All(42));
        ulong before = FamilyAbyssChallenge.RoomWaitSignature(frame, ignoreCountdown: true);
        using (var countdown = frame.SubMat(new Rect(1010, 649, 220, 22)))
            countdown.SetTo(Scalar.All(150));
        Assert.Equal(before, FamilyAbyssChallenge.RoomWaitSignature(frame, ignoreCountdown: true));
        using (var ready = frame.SubMat(new Rect(970, 650, 260, 30)))
            ready.SetTo(Scalar.All(151));
        Assert.NotEqual(before, FamilyAbyssChallenge.RoomWaitSignature(frame));
        using var notice = frame.SubMat(new Rect(430, 270, 420, 170));
        notice.SetTo(Scalar.All(240));
        ulong withNotice = FamilyAbyssChallenge.RoomWaitSignature(frame);
        notice.SetTo(Scalar.All(42));
        Assert.NotEqual(withNotice, FamilyAbyssChallenge.RoomWaitSignature(frame));
    }

    [LocalGuardRelay]
    public Task VisibleGuardCardIsOnlyTappedOnceAfterRelay() =>
        FamilyAbyssBattleReplay.Verify(Repository!, Path.Combine(Repository!, "assets"), guardOnly: true);

    private static string? Repository
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker", "Ninja3Worker.csproj")))
                    return dir.FullName;
            return null;
        }
    }

    private sealed class LocalGuardRelayAttribute : FactAttribute
    {
        public LocalGuardRelayAttribute()
        {
            var repository = Repository;
            string[] frames = [FamilyAbyssBattleReplay.EquippedCards, FamilyAbyssBattleReplay.BossWithCards,
                FamilyAbyssBattleReplay.FirstRelay];
            if (repository is null || frames.Any(frame => !File.Exists(Path.Combine(repository, frame))))
                Skip = "需要本地 152 装配、Boss 和接力实机截图。";
        }
    }

    private sealed class LocalAbyssReplayAttribute : TheoryAttribute
    {
        public LocalAbyssReplayAttribute()
        {
            var repository = Repository;
            if (repository is null ||
                !Directory.Exists(Path.Combine(repository, "tests/fixtures/evidence/2026-11-27/daily-exploration")) &&
                !Directory.Exists(Path.Combine(repository, "tests/fixtures/evidence/2026-12-02/185-family-cards")))
                Skip = "需要本地 152 与 185 深渊实机回放素材。";
        }
    }
}
