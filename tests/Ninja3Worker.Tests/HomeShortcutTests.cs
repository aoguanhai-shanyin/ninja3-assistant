using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HomeShortcutTests
{
    private const string Winter = "tests/fixtures/evidence/2026-12-10/friend-rice-185/";
    private const string Season = "tests/fixtures/evidence/2026-12-10/season-update/";
    private const string PetRun = "tests/fixtures/runtime/daily-cleanup/runs/";
    private const string PetPage = PetRun + "20261122-073457-400800-pet_feed/0009-pet-main-done.png";
    private const string Calendar = Winter + "monthly-calendar.png";
    private const string December19 = "tests/fixtures/evidence/2026-12-19/weekend-185/";
    private static readonly (string File, bool PetReady)[] Homes =
    [
        (PetRun + "20261119-113733-089300-pet_feed/0002-home-tap.png", true),
        (PetRun + "20261122-073950-848600-pet_feed/0001-home-done.png", false),
        ("tests/fixtures/evidence/2026-11-29/ocr-static/04-home.png", true),
        ("tests/fixtures/evidence/2026-12-06/family-boss-152-live/152-home.png", false),
        (Winter + "home.png", true),
        (Season + "event-home-185.png", true),
    ];

    [LocalReplay]
    public void HomeCaptionsWorkAcrossThemesAndDoNotMistakePatrolCountdownForEntry()
    {
        using var reader = new GameScreenReader(Assets, monthly: true, friends: true, petPatrol: true);
        foreach (var (file, petReady) in Homes)
        {
            using var image = Load(file);
            var screen = reader.ReadBgr(new(1, 1, Qpc.Now), image);
            Assert.Equal(GameScene.Home, screen.Scene);
            InRange(screen.Find(GameControl.OpenMonthlySignIn), new(53, 277));
            InRange(screen.Find(GameControl.OpenFriends), new(52, 365));
            if (petReady)
                InRange(reader.FindHomePetEntry(screen), new(141, 286));
            else
                Assert.Null(reader.FindHomePetEntry(screen));
        }

        static void InRange(ScreenPoint? point, ScreenPoint expected)
        {
            var actual = Assert.IsType<ScreenPoint>(point);
            Assert.InRange(actual.X, expected.X - 8, expected.X + 8);
            Assert.InRange(actual.Y, expected.Y - 8, expected.Y + 8);
        }
    }

    [LocalReplay]
    public void HomeShortcutsRejectDimmedFramesCoveredLabelsAndNeighborCaptions()
    {
        using var reader = new GameScreenReader(Assets, monthly: true, friends: true, petPatrol: true);
        using var home = Load(Winter + "home.png");
        using var dimmed = new Mat();
        home.ConvertTo(dimmed, home.Type(), alpha: .5);
        AssertNoShortcut(dimmed);
        using var wrongPage = Load(Winter + "friends.png");
        AssertNoShortcut(wrongPage);

        // Keep the home anchors and the old icons unchanged. Replace all three text labels
        // with the nearby "活动" or "好友" neighbors, shifting the replacement into each search slot.
        using var activities = new Mat(home, new Rect(25, 294, 58, 25));
        using var friends = new Mat(home, new Rect(24, 380, 58, 25));
        using var covered = home.Clone();
        using var atActivities = new Mat(covered, new Rect(25, 294, 58, 25));
        using var atFriends = new Mat(covered, new Rect(24, 380, 58, 25));
        using var atPet = new Mat(covered, new Rect(100, 299, 81, 34));
        atPet.SetTo(Scalar.Black);
        using var wrongPet = new Mat(covered, new Rect(108, 306, 58, 25));
        activities.CopyTo(wrongPet);
        activities.CopyTo(atFriends);
        friends.CopyTo(atActivities);
        Assert.Equal(GameScene.Home, AssertNoShortcut(covered).Scene);

        GameScreen AssertNoShortcut(Mat image)
        {
            var screen = reader.ReadBgr(new(1, 1, Qpc.Now), image);
            Assert.Null(screen.Find(GameControl.OpenMonthlySignIn));
            Assert.Null(screen.Find(GameControl.OpenFriends));
            Assert.Null(reader.FindHomePetEntry(screen));
            return screen;
        }
    }

    [LocalReplay]
    public async Task WinterHomeDispatchesOneTapThenVerifiesDestinationBeforeDoingPageWork()
    {
        using var home = Load(Winter + "home.png");
        foreach (bool pet in new[] { false, true })
        {
            using var page = Load(pet ? PetPage : Calendar);
            using var reader = new GameScreenReader(Assets, monthly: !pet, freeAttempts: pet, petPatrol: pet);
            var destination = reader.ReadBgr(new(1, 1, Qpc.Now), page);
            Assert.Equal(pet ? GameScene.PetPatrol : GameScene.MonthlySignIn, destination.Scene);
            if (pet) Assert.Null(destination.Back); // Doing the task must not trigger the generic return-to-home tap.
            ReplayStep[] steps = [pet ? new("pet", 141, 286) : new("activities", 54, 277), new("verified destination")];
            var device = new ReplayDevice(steps, [SimulationReplay.ToCapture(home), SimulationReplay.ToCapture(page)]);
            await using var ocr = new OcrQueue(simulatedDelayMs: 20);
            IFramePolicy activity = pet ? new PetPatrol(Assets, ocr, "exp") : new MonthlySignIn(Assets, ocr);
            using var cleanup = (IDisposable)activity;
            using var touch = new TouchLoop(device);
            using var loop = new FrameLoop(device, activity, touch, new(1, 20, 10));
            var until = DateTime.UtcNow.AddSeconds(8);
            while (device.Index == 0 && DateTime.UtcNow < until)
            {
                Assert.Equal(0, ocr.Submissions);
                await Task.Delay(25);
            }
            while (ocr.Submissions == 0 && DateTime.UtcNow < until)
                await Task.Delay(25);
            await touch.Pause();
            Assert.Null(loop.Fault ?? touch.Fault);
            Assert.Equal(1, device.Index);
            Assert.True(ocr.Submissions > 0); // Only existing dynamic fields inside each destination use OCR.
        }
    }

    [LocalCalendar]
    public async Task MonthlySidebarScrollAvoidsRewardsAndDismissesOnlyAnItemDescription()
    {
        using var calendar = Load(December19 + "073738-sidebar.png");
        using var tooltip = Load(December19 + "073819-tooltip.png");
        using var signed = Load(December19 + "074759-signed.png");
        using var dimmed = new Mat();
        calendar.ConvertTo(dimmed, calendar.Type(), .3);
        var device = new MockTouch();
        await using var ocr = new OcrQueue(Assets);
        using var task = new MonthlySignIn(Assets, ocr);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        await Feed(dimmed, 350);
        Assert.Empty(device.Presses);
        await Feed(tooltip, 1800, () => device.DownCount > 0);
        Assert.Equal(new ScreenPoint(462, 110), Assert.Single(device.Presses));
        await Feed(calendar, 6500, () => device.UpCount >= 2);
        var moves = device.Presses.Skip(1).ToArray();
        Assert.NotEmpty(moves);
        Assert.All(moves, p => Assert.InRange(p.X, 855, 869));
        Assert.Equal(625, moves[0].Y);
        Assert.Equal(365, moves[^1].Y);
        Assert.False(task.Completion.IsCompleted);
        await Feed(signed, 6500, () => task.Completion.IsCompleted);
        Assert.Equal(new SignInDecision(SignInAction.Complete, 19), await task.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(moves.Length + 1, device.Presses.Count);

        async Task Feed(Mat image, int duration, Func<bool>? done = null)
        {
            var pixels = SimulationReplay.ToCapture(image);
            long end = Qpc.Now + Qpc.Milliseconds(duration);
            while (Qpc.Now < end && done?.Invoke() != true)
            {
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                task.Recognize(stamp, pixels);
                task.Decide(stamp, touch);
                await Task.Delay(45);
            }
        }
    }

    private sealed class LocalCalendarAttribute : FactAttribute
    {
        public LocalCalendarAttribute()
        {
            if (Repository is not { } repo ||
                !File.Exists(Path.Combine(repo.FullName, December19 + "073738-sidebar.png")) ||
                !File.Exists(Path.Combine(repo.FullName, December19 + "073819-tooltip.png")) ||
                !File.Exists(Path.Combine(repo.FullName, December19 + "074759-signed.png")) ||
                !File.Exists(Path.Combine(Assets, "ocr/ppocrv6-small/rec.onnx")))
                Skip = "需要 185 的签到列表、道具说明实拍和 OCR 资源。";
        }
    }

    private static Mat Load(string path) => Cv2.ImRead(Path.Combine(Repository!.FullName, path));
    private static readonly DirectoryInfo? Repository = FindRepo();
    private static string Assets => Environment.GetEnvironmentVariable("NINJA3_NAV_REPLAY_ASSETS")
        ?? Path.Combine(Repository!.FullName, "assets");
    private static DirectoryInfo? FindRepo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir;
        return null;
    }
    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Repository is not { } repo ||
                Homes.Select(x => x.File).Concat([PetPage, Calendar, Winter + "friends.png"])
                    .Any(path => !File.Exists(Path.Combine(repo.FullName, path))) ||
                !File.Exists(Path.Combine(Assets, "daily-cleanup/home-activities-caption.png")))
                Skip = "需要本地实拍和候选资源。";
        }
    }
}
