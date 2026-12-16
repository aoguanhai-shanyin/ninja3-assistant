using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowSafeRoomTests
{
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
