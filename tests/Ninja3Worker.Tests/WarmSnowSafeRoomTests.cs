using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowSafeRoomTests
{
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(1, 1, true)]
    [InlineData(3, 2, true)]
    [InlineData(2, 3, true)]
    [InlineData(3, 3, false)]
    [InlineData(null, 1, false)]
    [InlineData(1, null, false)]
    [InlineData(-1, 0, false)]
    [InlineData(1, 4, false)]
    public void ChapterTravelRequiresTwoValidRowsAndAnOutstandingDaily(int? relics, int? kills, bool expected) =>
        Assert.Equal(expected, WarmSnowSafeRoom.HasPendingDaily(relics, kills));

    [Theory]
    [InlineData(0, 0, false, true)]
    [InlineData(2, 1, false, true)]
    [InlineData(2, 3, true, true)]
    [InlineData(3, 0, false, false)]
    [InlineData(0, 3, false, false)]
    [InlineData(null, 0, false, false)]
    [InlineData(0, null, false, false)]
    public void ACarriedRunNeedsARecheckBeforeLeavingWithUnclaimedRelics(
        int? relics, int? kills, bool killClaimed, bool expected)
    {
        var recovery = new WarmSnowSafeRoom();
        using var frame = TestFrames.Read("WarmSnow", "daily-edge-door", new Rect(1096, 276, 184, 288));
        var room = new WarmSnowRunPage(WarmSnowRunStage.SafeRoom, Exit: new(1224, 52));
        bool Allowed() => recovery.CanUseDailyPortal(relics, kills, false, killClaimed);
        Assert.False(Allowed());
        Assert.True(recovery.TryRecheck(room, Qpc.Milliseconds(12_000), frame));
        Assert.False(Allowed());
        Assert.False(recovery.ConfirmProgress(new(WarmSnowPanel.Landing), default, false));
        Assert.False(Allowed());
        Assert.False(recovery.ConfirmProgress(new(WarmSnowPanel.DailyTasks, Relics: relics,
            Monsters: kills, MonstersClaimed: killClaimed), default, false));
        Assert.Equal(expected, Allowed());
    }

    [LocalDailyRoom]
    public Task ResumedDailyUsesTheBlankPortalOnlyAfterReadingTheRemainingKills() =>
        CheckBlankPortal(expireFirst: false);

    [LocalDailyRoom]
    public Task ExpiredBlankPortalPressDoesNotSpendOneOfTheTwoAttempts() =>
        CheckBlankPortal(expireFirst: true);

    private static async Task CheckBlankPortal(bool expireFirst)
    {
        using var daily = new WarmSnowDaily(Path.Combine(Root, "assets"), _ => { }, clock: RoomDate);
        var portal = new ScreenPoint(1246, 420);
        var device = new MockTouch { ExpireOnce = expireFirst ? [portal] : null };
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        int sequence = 0, second = 14;
        Tick(daily, touch, "081011-841", ++sequence, 0);
        Tick(daily, touch, "081011-841", ++sequence, 13); // Still waiting for the first daily read.
        Assert.Equal(0, Offered());
        Assert.Empty(device.Presses);
        await Press("080853-571", 1, new(1191, 108));
        long afterClose = Offered();
        Tick(daily, touch, "081014-200", ++sequence, second++); // The ring is behind a loading overlay.
        Assert.Equal(afterClose, Offered());
        Assert.Single(device.Presses);
        await Press("081011-841", 2, portal);
        if (expireFirst) Assert.Empty(device.ExpireOnce!);
        await Press("081011-841", 3, portal);
        long offered = Offered();
        Tick(daily, touch, "081011-841", ++sequence, second);
        Assert.Equal(offered, Offered());
        Assert.Equal(3, device.Presses.Count);
        Assert.Equal(3, Volatile.Read(ref device.UpCount));
        Assert.False(daily.Completion.IsCompleted);

        long Offered() => ProtocolJson.ToElement(touch.Metrics()).GetProperty("offered").GetInt64();

        async Task Press(string file, int count, ScreenPoint target)
        {
            // A timed-out touch needs a new frame. Keep each replay step beyond the normal tap interval.
            for (int i = 0; i < 4 && Volatile.Read(ref device.DownCount) < count; i++)
            {
                Tick(daily, touch, file, ++sequence, second);
                second += 3;
                await Task.Delay(40);
            }
            await Expect(device, count, target);
        }
    }

    [LocalDailyRoom]
    public async Task SlowMenuResponseStillAllowsTemporaryExitWithoutAbandoningTheRun()
    {
        using var daily = new WarmSnowDaily(Path.Combine(Root, "assets"), _ => { }, clock: RoomDate);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Tick(daily, touch, "081011-841", 1, 0);
        Tick(daily, touch, "081011-841", 2, 70);
        await Expect(device, 1, new(1224, 52));
        Tick(daily, touch, "081014-200", 3, 72);
        Tick(daily, touch, "081014-200", 4, 93);
        Assert.False(daily.Completion.IsCompleted);
        Tick(daily, touch, "081212-734", 5, 108);
        await Expect(device, 2, new(58, 43));
        Tick(daily, touch, "080834-090", 6, 111);
        await Expect(device, 3, new(640, 415));
        Assert.False(daily.Completion.IsCompleted);
    }

    [LocalDailyRoom]
    public async Task OnlyTheFirstDispatchedRecoveryTapCanExtendTheTimeout()
    {
        foreach (bool expired in new[] { true, false })
        {
            using var daily = new WarmSnowDaily(Path.Combine(Root, "assets"), _ => { }, clock: RoomDate);
            var device = new MockTouch { ExpireOnce = expired ? [new(1224, 52)] : null };
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            Tick(daily, touch, "081011-841", 1, 0);
            Tick(daily, touch, "081011-841", 2, 70);
            if (!expired)
            {
                await Expect(device, 1, new(1224, 52));
                Tick(daily, touch, "081011-841", 3, 83);
                await Expect(device, 2, new(1224, 52));
            }
            Tick(daily, touch, "081014-200", 4, 93);
            if (!expired)
            {
                Assert.False(daily.Completion.IsCompleted);
                Tick(daily, touch, "081014-200", 5, 117);
            }
            Assert.True(daily.Completion.IsFaulted);
            await Assert.ThrowsAsync<ActivityDeferredTodayException>(() => daily.Completion);
            Assert.Equal(expired ? 0 : 2, device.Presses.Count);
        }
    }

    private static DateTimeOffset RoomDate() => new(2026, 12, 19, 8, 10, 0, TimeSpan.FromHours(8));

    private static void Tick(WarmSnowDaily daily, TouchLoop touch, string file, int sequence, int second)
    {
        using var image = Cv2.ImRead(RoomFrame(file));
        byte[] pixels = SimulationReplay.ToCapture(image);
        Assert.True(touch.TryStamp(sequence, out var stamp));
        daily.Recognize(stamp, pixels);
        daily.Decide(stamp, touch, stamp.CapturedAt + Qpc.Milliseconds(second * 1000));
    }

    private static async Task Expect(MockTouch device, int count, ScreenPoint point)
    {
        for (int i = 0; i < 100 && device.UpCount < count; i++) await Task.Delay(10);
        Assert.Equal(count, device.Presses.Count);
        Assert.Equal(point, device.LastPoint);
    }

    private static string RoomFrame(string file) => Path.Combine(Root, "tests/fixtures/warm-snow", $"185-1219-{file}.png");

    private sealed class LocalDailyRoomAttribute : FactAttribute
    {
        public LocalDailyRoomAttribute()
        {
            if (new[] { "080853-571", "081011-841", "081014-200", "081212-734", "080834-090" }
                    .Any(name => !File.Exists(RoomFrame(name))) ||
                !File.Exists(Path.Combine(Root, "assets/warm-snow/room-menu.png")))
                Skip = "需要 185 的雪落续跑、日常和暂时离开实拍以及本地素材。";
        }
    }

    [Theory]
    [InlineData("084423-0844-snow185-inprogress.png", true, "Chest")]
    [InlineData("135737-185-v20-same-run-confirm.png", true, "Chest")]
    [InlineData("091624-0916-auto-relic-equipped.png", true, "ChapterGuide")]
    [InlineData("091701-0917-right-edge-check.png", true, "ChapterGuide")]
    [InlineData("095548-0955-room-progression.png", true, "ChapterGuide")]
    [InlineData("124002-1240-watch-1.png", true, "ClearGuide")]
    [InlineData("124114-1241-185-close-final-modal-for-handoff.png", true, "ClearGuide")]
    [InlineData("boss-portal-144608221.png", true, "Portal")]
    [InlineData("boss-portal-144625996.png", true, "Portal")]
    [InlineData("boss-portal-144719716.png", true, "Portal")]
    [InlineData("boss-portal-023334-before.png", true, "Portal")]
    [InlineData("boss-portal-023334-trigger.png", true, "Portal")]
    [InlineData("boss-portal-023450-before.png", true, "Portal")]
    [InlineData("boss-portal-023450-trigger.png", true, "Portal")]
    [InlineData("boss-portal-023450-trigger.png", false, "SafeRoom")]
    [InlineData("rest-statue-stairs-171651.png", true, "RestStatueApproach")]
    [InlineData("rest-statue-stairs-171810.png", true, "RestStatueApproach")]
    [InlineData("rest-statue-stairs-171810.png", false, "SafeRoom")]
    [InlineData("boss-portal-144608221.png", false, "SafeRoom")]
    [InlineData("091624-0916-auto-relic-equipped.png", false, "SafeRoom")]
    [InlineData("152-merchant.jpg", true, "SafeRoom")]
    public async Task RecognizesTheFirstRoomOfAResumedRun(string file, bool explore, string stage)
    {
        var path = Path.Combine(Root, "tests/fixtures/warm-snow", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        List<string> messages = [];
        using var daily = new WarmSnowDaily(Path.Combine(Root, "assets"), messages.Add, explore);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var frame));
        daily.Recognize(frame, SimulationReplay.ToCapture(bgr));
        daily.Decide(frame, touch);
        Assert.Contains("雪落忍界：" + stage, messages);
    }

    [Theory]
    [InlineData("084423-0844-snow185-inprogress.png", 922, 453, 893, 325, 58, 34)]
    [InlineData("091624-0916-auto-relic-equipped.png", 1117, 438, 1108, 407, 21, 19)]
    [InlineData("091701-0917-right-edge-check.png", 892, 438, 863, 426, 27, 22)]
    [InlineData("124002-1240-watch-1.png", 936, 476, 923, 479, 39, 44)]
    [InlineData("124114-1241-185-close-final-modal-for-handoff.png", 936, 476, 920, 230, 230, 126)]
    [InlineData("boss-portal-144608221.png", 753, 366, 696, 310, 114, 114)]
    [InlineData("boss-portal-144625996.png", 753, 366, 685, 431, 140, 30)]
    [InlineData("boss-portal-144719716.png", 753, 366, 621, 333, 46, 85)]
    [InlineData("rest-statue-stairs-171651.png", 915, 472, 803, 316, 44, 94)]
    [InlineData("rest-statue-stairs-171810.png", 915, 472, 985, 316, 46, 94)]
    [InlineData("rest-statue-stairs-171810.png", 915, 472, 847, 550, 136, 26)]
    [InlineData("boss-portal-144608221.png", 753, 366, 679, 529, 151, 35)]
    [InlineData("boss-portal-023334-before.png", 753, 366, 718, 331, 70, 70)]
    [InlineData("boss-portal-023334-trigger.png", 753, 366, 685, 431, 140, 30)]
    [InlineData("boss-portal-023450-before.png", 753, 366, 679, 529, 151, 35)]
    [InlineData("boss-portal-023450-trigger.png", 753, 366, 621, 333, 46, 85)]
    public void APartialMatchDoesNotAuthorizeAnInteraction(string file, int x, int y,
        int left, int top, int width, int height)
    {
        var path = Path.Combine(Root, "tests/fixtures/warm-snow", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(Root, "assets"), navigation: true, warmSnow: true);
        var action = Read();
        Assert.Equal(new ScreenPoint(x, y), action.Point);
        Assert.NotNull(action.Exit);
        Cv2.Rectangle(rgba, new(left, top, width, height), Scalar.Black, -1);
        var obscured = Read();
        Assert.Equal(WarmSnowRunStage.SafeRoom, obscured.Stage);
        Assert.Null(obscured.Point);
        Assert.Equal(action.Exit, obscured.Exit);
        Cv2.Rectangle(rgba, new(1176, 15, 92, 79), Scalar.Black, -1);
        Assert.Equal(WarmSnowRunStage.Unknown, Read().Stage);

        WarmSnowRunPage Read()
        {
            var room = reader.ReadWarmSnowFrame(rgba, 0, 0, false, preferCombat: false, explore: true).Run;
            return WarmSnowSafeRoom.Resolve(reader, rgba, room, explore: true);
        }
    }

    [Fact]
    public void DailyRecheckNeedsAnOpenDoorAndDoesNotLoopBeforeOrAfterTheTaskPanel()
    {
        using var frame = TestFrames.Read("WarmSnow", "daily-edge-door", new Rect(1096, 276, 184, 288));
        using var fade = WarmSnowFrames.Read("relic-portal-fade");
        var recovery = new WarmSnowSafeRoom();
        var room = new WarmSnowRunPage(WarmSnowRunStage.SafeRoom, Exit: new(1224, 52));
        long delay = Qpc.Milliseconds(12_000);
        Assert.Equal(new ScreenPoint(1240, 420), WarmSnowUnlabelledPortal.Read(frame));
        Assert.False(recovery.TryRecheck(room, delay - 1, frame));
        Assert.False(recovery.TryRecheck(room with { Exit = null }, delay, frame));
        Assert.False(recovery.TryRecheck(room with { Stage = WarmSnowRunStage.RestStatueApproach }, delay, frame));
        Assert.False(recovery.TryRecheck(room, delay, fade));
        Assert.True(recovery.TryRecheck(room, delay, frame));
        Assert.False(recovery.TryRecheck(room, delay * 2, frame));
        Assert.False(recovery.ConfirmProgress(new(WarmSnowPanel.RunExitMenu), default, false));
        Assert.False(recovery.ConfirmProgress(new(WarmSnowPanel.Landing), default, false));
        Assert.False(recovery.TryRecheck(room, delay * 3, frame));
        Assert.False(recovery.ConfirmProgress(new(WarmSnowPanel.DailyTasks, Relics: 3, Monsters: 2,
            RelicsClaimed: true), default, false));
        Assert.False(recovery.ConfirmProgress(default, room, false));
        Assert.False(recovery.TryRecheck(room, delay * 4, frame));
        var door = new WarmSnowRunPage(WarmSnowRunStage.Portal, new(1240, 420), room.Exit, Unlabelled: true);
        Assert.True(recovery.ConfirmProgress(default, door, false));
        Assert.False(recovery.ConfirmProgress(default, door, false));
    }

    [Fact]
    public void DailyReadbackAndReturningToTheSameStatueDoNotConfirmRecovery()
    {
        var recovery = new WarmSnowSafeRoom();
        var room = new WarmSnowRunPage(WarmSnowRunStage.SafeRoom, Exit: new(1224, 52));
        var statue = room with { Stage = WarmSnowRunStage.RestStatueApproach, Point = new(915, 472) };
        var portal = room with { Stage = WarmSnowRunStage.Portal, Point = new(753, 366) };
        Assert.True(recovery.TryRecheck(room, Qpc.Milliseconds(12_000)));
        Assert.False(recovery.ConfirmProgress(default, portal, false));
        Assert.False(recovery.ConfirmProgress(new(WarmSnowPanel.DailyTasks, Relics: 3, Monsters: 3,
            RelicsClaimed: true, MonstersClaimed: true), default, false));
        Assert.False(recovery.ConfirmProgress(new(WarmSnowPanel.Landing), default, false));
        Assert.False(recovery.ConfirmProgress(default, default, false));
        Assert.False(recovery.ConfirmProgress(default, room, false));
        Assert.False(recovery.ConfirmProgress(default, statue, false));
        Assert.False(recovery.TryRecheck(statue, Qpc.Milliseconds(69_000)));
        Assert.True(recovery.ConfirmProgress(default, portal, false));
        Assert.False(recovery.ConfirmProgress(default, portal, false));
    }

    [Fact]
    public void RechecksOnlyOnceAfterAStalledRoomWithAVerifiedMenu()
    {
        var recovery = new WarmSnowSafeRoom();
        var room = new WarmSnowRunPage(WarmSnowRunStage.SafeRoom, Exit: new(1223, 54));
        long delay = Qpc.Milliseconds(12_000);
        Assert.False(recovery.TryRecheck(room, delay - 1));
        Assert.False(recovery.TryRecheck(room with { Exit = null }, delay));
        Assert.False(recovery.TryRecheck(room with { Stage = WarmSnowRunStage.Unknown }, delay));
        Assert.False(recovery.TryRecheck(room with { Stage = WarmSnowRunStage.Portal }, delay));
        Assert.True(recovery.TryRecheck(room, delay));
        Assert.False(recovery.TryRecheck(room, delay * 2));
    }

    private static string Root
    {
        get
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
                root = root.Parent ?? throw new DirectoryNotFoundException();
            return root.FullName;
        }
    }
}
