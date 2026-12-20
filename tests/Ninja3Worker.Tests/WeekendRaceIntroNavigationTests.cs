using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendRaceIntroNavigationTests
{
    private const string Screens = "tests/fixtures/evidence/2026-12-19/weekend-185/";
    private const string Intro = Screens + "race-first-intro.png";
    private const string Guide = Screens + "race-first-guide.png";
    private const string Lobby = Screens + "race-lobby-plain.png";
    private const string Glare = Screens + "race-lobby-glint.png";
    private const string Race = "tests/fixtures/evidence/2026-12-12/race-settlement/";

    [LocalReplay(Lobby, "assets/ocr/ppocrv6-small/det.onnx")]
    public async Task WeekendPreflightOpensSquadTenFromHomeBeforeStartingRace()
    {
        string assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(assets);
        using var navigation = new TaskMenuNavigation(assets, ocr);
        using var daily = new DailySequence(_ => { }, navigation: navigation);
        int starts = 0;
        daily.Add("周末活动", () => { Interlocked.Increment(ref starts); return null; }, squad: 10);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        await PressFrom(Lobby, new(53, 38));
        await PressFrom(Race + "hall-185.png", new(65, 50));
        await PressFrom(Race + "home-185.png", new(154, 646));
        Assert.True(navigation.PreparingSquad);
        Assert.Equal(0, Volatile.Read(ref starts));

        async Task PressFrom(string file, ScreenPoint expected)
        {
            byte[] pixels = Capture(file);
            int before = device.UpCount;
            long deadline = Qpc.Now + Qpc.Milliseconds(4000);
            while (Volatile.Read(ref device.UpCount) == before && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++sequence, out var frame));
                daily.Recognize(frame, pixels);
                daily.Decide(frame, touch);
                await Task.Delay(25);
            }
            Assert.Equal(before + 1, device.UpCount);
            Assert.Equal(expected, device.LastPoint);
        }
    }

    [LocalReplay(Intro, Guide)]
    public Task RaceIntroReturnsViaHallBeforePreparingTheSquad() =>
        ReturnViaHall(Capture(Intro), Capture(Guide), Capture(Intro), new(62, 55));

    [LocalReplay(Lobby, Glare, Screens + "race-admitted.png")]
    public Task MatchAdmissionBlocksTheDimmedArrowAndStartButton() =>
        ReturnViaHall(Capture(Glare), Capture(Screens + "race-admitted.png"), Capture(Lobby), new(53, 38));

    [Fact]
    public void APlayButtonConfirmsOnlyTheBackArrowOnTheRankingPage()
    {
        using var lobby = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(65, 113, 185, 255));
        // Synthetic arrow, ranking tabs and the play button. No player names or artwork.
        Cv2.Rectangle(lobby, new Rect(35, 35, 34, 6), Scalar.White, -1);
        Cv2.Rectangle(lobby, new Rect(35, 24, 14, 28), Scalar.White, -1);
        Cv2.Rectangle(lobby, new Rect(78, 94, 129, 8), Scalar.White, -1);
        Cv2.Rectangle(lobby, new Rect(473, 94, 103, 8), Scalar.White, -1);
        Cv2.Rectangle(lobby, new Rect(845, 626, 292, 65), Scalar.Black, -1);
        Cv2.Rectangle(lobby, new Rect(858, 633, 80, 46), new Scalar(225, 85, 52, 255), -1);
        Cv2.FillConvexPoly(lobby, [new(891, 643), new(891, 671), new(913, 657)], Scalar.White);
        Cv2.Rectangle(lobby, new Rect(970, 650, 115, 8), Scalar.White, -1);
        Assert.Equal(new ScreenPoint(53, 38), TaskMenuNavigation.ReadRaceMenuBack(lobby));

        foreach (var missing in new[] { new Rect(20, 10, 60, 62), new Rect(78, 90, 129, 26),
            new Rect(473, 90, 103, 26), new Rect(858, 633, 30, 46), new Rect(890, 642, 26, 31),
            new Rect(970, 642, 115, 28), new Rect(948, 633, 181, 48) })
        {
            using var covered = lobby.Clone();
            Cv2.Rectangle(covered, missing, Scalar.All(130), -1);
            Assert.Null(TaskMenuNavigation.ReadRaceMenuBack(covered));
        }
    }

    [LocalReplay(Screens + "race-spectate-lobby.png", Screens + "race-spectate-after-score.png", Race + "matching-185.png")]
    public Task SpectateLobbyReturnsOnlyAfterRecheckingTheArrow() =>
        VerifyMatchingTransition(Screens + "race-spectate-lobby.png", Screens + "race-spectate-after-score.png");

    [LocalReplay(Screens + "race-admitted.png", Screens + "race-spectate-after-score.png", "assets/ocr/ppocrv6-small/det.onnx")]
    public async Task RotationDoesNotExitMatchAdmissionBasedOnRankingText()
    {
        string assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(assets);
        using var rotation = new WeekendRotation(assets, ocr, WeekendRotation.ParseOptions("multiplayer=unlimited"),
            (_, _) => throw new InvalidOperationException("未确认活动卡片时不应启动子活动。"), _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        await Observe("race-admitted.png", () => ocr.Submissions >= 3);
        Assert.Empty(device.Presses);
        await Observe("race-spectate-after-score.png", () => Volatile.Read(ref device.UpCount) == 1);
        Assert.Equal(new ScreenPoint(53, 38), Assert.Single(device.Presses));
        Assert.False(rotation.Completion.IsCompleted);

        async Task Observe(string name, Func<bool> done)
        {
            byte[] pixels = Capture(Screens + name);
            long deadline = Qpc.Now + Qpc.Milliseconds(9000);
            while (!done() && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++sequence, out var frame));
                rotation.Recognize(frame, pixels);
                rotation.Decide(frame, touch);
                await Task.Delay(50);
            }
            Assert.True(done());
        }
    }

    [LocalReplay(Lobby, Glare, Race + "matching-185.png")]
    public Task IdleRaceLobbyReturnsOnlyWhileTheStartButtonIsVisible() => VerifyMatchingTransition(Lobby, Glare);

    private static Task VerifyMatchingTransition(string initial, string resumed)
    {
        using var lobby = Cv2.ImRead(Path.Combine(Root!, initial));
        using var matching = Cv2.ImRead(Path.Combine(Root!, Race + "matching-185.png"));
        // Keep the current leaderboard and back arrow but replace the action button with the matching strip.
        var region = new Rect(810, 630, 470, 90);
        using var strip = matching.SubMat(region);
        using var button = lobby.SubMat(region);
        strip.CopyTo(button);
        return ReturnViaHall(Capture(initial), SimulationReplay.ToCapture(lobby), Capture(resumed), new(53, 38));
    }

    private static async Task ReturnViaHall(byte[] initial, byte[] blocked, byte[] resumed, ScreenPoint expected)
    {
        using var navigation = new TaskMenuNavigation(Path.Combine(Root!, "assets"));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        Assert.True(Tick(initial));
        Assert.True(navigation.HasEnteredGame, navigation.EntryDiagnostic);
        Assert.True(navigation.AtTaskMenu, navigation.EntryDiagnostic);
        Assert.Empty(device.Presses);

        // An overlay or matching transition must cancel the pending return.
        Assert.True(Tick(blocked));
        Assert.True(Tick(blocked));
        Assert.Empty(device.Presses);
        Assert.False(navigation.AtTaskMenu);

        await Exit(resumed, expected);
        await Exit(Capture(Race + "hall-185.png"), new(65, 50));
        Assert.False(Tick(Capture(Race + "home-185.png")));
        Assert.Equal(2, device.Presses.Count);
        Assert.True(navigation.NeedsSquad(10));

        async Task Exit(byte[] pixels, ScreenPoint point)
        {
            int before = device.Presses.Count;
            Assert.True(Tick(pixels));
            Assert.Equal(before, device.Presses.Count);
            Assert.True(Tick(pixels));
            for (int i = 0; i < 50 && Volatile.Read(ref device.UpCount) == before; i++)
                await Task.Delay(15);
            Assert.Equal(before + 1, device.UpCount);
            Assert.Equal(point, device.LastPoint);
        }

        bool Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            navigation.Recognize(frame, pixels);
            return navigation.ReturnToHome(frame, touch);
        }
    }

    [LocalReplay(Intro)]
    public void IntroRequiresVisibleArrowTitleStoreAndEntry() =>
        CheckMissingControls(Intro, new(20, 13, 90, 90), new(316, 117, 440, 185),
            new(1160, 0, 120, 105), new(936, 600, 275, 71));

    [LocalReplay(Lobby)]
    public void LobbyRequiresArrowRankingTabsAndStartButtonWithText() =>
        CheckMissingControls(Lobby, new(18, 4, 70, 69), new(70, 83, 145, 39), new(462, 83, 125, 39),
            new(850, 630, 295, 80), new(930, 657, 120, 35));

    private static void CheckMissingControls(string file, params Rect[] controls)
    {
        using var navigation = new TaskMenuNavigation(Path.Combine(Root!, "assets"));
        using var original = Cv2.ImRead(Path.Combine(Root!, file));
        long sequence = 0;
        foreach (var missing in controls)
        {
            using var image = original.Clone();
            Cv2.Rectangle(image, missing, Scalar.Black, -1);
            navigation.Recognize(new(++sequence, 0, Qpc.Now), SimulationReplay.ToCapture(image));
            Assert.False(navigation.AtTaskMenu, navigation.EntryDiagnostic);
        }
    }

    private static byte[] Capture(string file)
    {
        using var image = Cv2.ImRead(Path.Combine(Root!, file));
        return SimulationReplay.ToCapture(image);
    }

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute(params string[] files)
        {
            if (Root is not { } root || files.Concat(new[] { Race + "hall-185.png", Race + "home-185.png",
                "assets/daily-cleanup/rank.png" }).Any(file => !File.Exists(Path.Combine(root, file))))
                Skip = "需要多人竞速介绍、教学、集会所和主页实拍以及导航素材。";
        }
    }
}
