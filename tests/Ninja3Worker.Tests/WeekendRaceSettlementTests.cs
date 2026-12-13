using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendRaceSettlementTests
{
    [Fact]
    public void OpeningAssetOverrideIsLimitedToExplicitSameScreenReview()
    {
        var path = Path.GetFullPath("opening-review");
        string[] opts = ["--weekend-wall-review", "--weekend-sprint-test", "--weekend-opening-assets", path];
        Assert.Equal(path, WeekendRace.ResolveOpeningAssets("installed", "samescreen", "unlimited", opts));
        Assert.Equal("installed", WeekendRace.ResolveOpeningAssets("installed", "multiplayer", "unlimited", opts));
        Assert.Equal("installed", WeekendRace.ResolveOpeningAssets("installed", "samescreen", "5", opts));
        Assert.Equal("installed", WeekendRace.ResolveOpeningAssets("installed", "samescreen", "unlimited", opts[1..]));
    }

    [Fact]
    public void ScoredSkateDoesNotEnableUnscoredReviewOrOtherActivities()
    {
        var path = Path.GetFullPath("opening-scored");
        string[] args = ["--weekend-scored-skate", "--weekend-opening-assets", path];
        Assert.True(WeekendRace.IsScoredSkate("samescreen", "25", args));
        Assert.False(WeekendRace.IsScoredSkate("samescreen", "unlimited", args));
        Assert.False(WeekendRace.IsScoredSkate("multiplayer", "25", args));
        Assert.False(WeekendRace.IsScoredSkate("samescreen", "25", [..args, "--weekend-wall-review"]));
        Assert.Equal(path, WeekendRace.ResolveOpeningAssets("installed", "samescreen", "25", args));
    }

    [Fact]
    public void RespawnCanLatchOnFirstRecognizedFrameButRecoveryRequiresVisibleControls()
    {
        Assert.False(WeekendRace.ShouldLatchRespawn(WeekendPhase.Respawn, true, false));
        Assert.False(WeekendRace.ShouldLatchRespawn(WeekendPhase.Lobby, true, true));
        Assert.True(WeekendRace.ShouldLatchRespawn(WeekendPhase.Respawn, true, true));
        var race = new WeekendScreen(default, WeekendPhase.Race, Marker());
        Assert.False(WeekendRace.CanResumeAfterRespawn(race));
        Assert.False(WeekendRace.CanResumeAfterRespawn(race with { ControlsVisible = true, Obscured = true }));
        Assert.True(WeekendRace.CanResumeAfterRespawn(race with { ControlsVisible = true }));
    }

    [Fact]
    public async Task DropOnlyRevocationPreservesTheRaceSkateJumpPair()
    {
        var device = new RaceTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(touch.TryStamp(1, out var frame));
        Assert.True(new BattleMovement().RaceSkate(frame, touch));
        Assert.True(touch.Revoke(frame, 1));
        await Task.Delay(470);
        await touch.Pause().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(new[] { 2, 2 }, device.Fingers.Take(2));
        Assert.DoesNotContain(1, device.Fingers);
    }

    private sealed class RaceTouch : ITouchDevice
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<int> Fingers = new();
        public bool TryDown(int finger, int x, int y, long deadline, out long started)
        {
            started = Qpc.Now;
            if (started > deadline) return false;
            Fingers.Enqueue(finger);
            return true;
        }
        public void Up(int finger) { }
    }

    [Fact]
    public async Task PitJumpDeliversBothDownsFromAnAgedFrame()
    {
        var device = new RaceTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(touch.TryStamp(1, out var frame));
        long now = Qpc.Now;
        var aged = frame with { CapturedAt = now - Qpc.Milliseconds(110) };
        Assert.True(touch.Submit(WeekendRace.CreatePitJump(aged, new ScreenPoint(1090, 630), now)));
        await Task.Delay(235);
        await touch.Pause().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(new[] { 5, 5 }, device.Fingers);
    }

    [Fact]
    public void FrozenRaceCaptureMustBeByteIdenticalEvenOutsideProbeRows()
    {
        int pitch = FrameLoop.Width * 4;
        byte[] capture = new byte[FrameLoop.Height * pitch];
        capture[17 * pitch + 29] = 173;
        using var upright = new Mat();
        GameScreenReader.CopyUpright(capture, upright);
        Assert.True(WeekendRace.IsSameCapture(capture, upright));
        capture[17 * pitch + 29] = 174;
        Assert.False(WeekendRace.IsSameCapture(capture, upright));
        Assert.False(WeekendRace.IsSameCapture(capture.AsSpan(1), upright));
    }

    [Fact]
    public void StandingsLabelDoesNotGivePermissionToTapARankingRow()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Assert.False(WeekendVision.HasResultConfirm(Marker("standings"), frame));
        Assert.Null(new WeekendScreen(default, WeekendPhase.Unknown, Marker("standings")).ContinueAfterRace);
    }

    [Fact]
    public void PitJumpIsTwoDistinctTapsOnTheJumpControl()
    {
        long now = Qpc.Milliseconds(1000);
        var frame = new FrameStamp(1, 2, now - Qpc.Milliseconds(30));
        var point = new ScreenPoint(1090, 630);
        var plan = WeekendRace.CreatePitJump(frame, point, now);
        Assert.Equal(frame, plan.Frame);
        Assert.False(plan.Continuous);
        Assert.Equal(5, plan.Finger);
        Assert.Equal(2, plan.Steps.Length);
        var first = plan.Steps[0];
        var second = plan.Steps[1];
        Assert.Equal((point.X, point.Y), (first.X, first.Y));
        Assert.Equal((point.X, point.Y), (second.X, second.Y));
        Assert.True(first.Immediate);
        Assert.False(second.Immediate);
        Assert.Equal(now, first.Due);
        Assert.Equal(now + Qpc.Milliseconds(160), second.Due);
        Assert.True(first.Release < second.Due);
        Assert.True(second.Deadline < second.Release && second.Release < plan.ExpiresAt);
    }

    [Fact]
    public void ReviewStopsAtTheLobbyOnlyAfterOneSettlement()
    {
        Assert.False(WeekendRace.ShouldStopForReview(true, 0));
        Assert.True(WeekendRace.ShouldStopForReview(true, 1));
        Assert.False(WeekendRace.ShouldStopForReview(false, 1));
    }

    [Fact]
    public void OnlyPendingMatchingRequestsCanBeRetriedAfterSixSeconds()
    {
        long sent = Qpc.Milliseconds(1000);
        Assert.False(WeekendRace.CanRetryQueue(0, Qpc.Milliseconds(9000)));
        Assert.False(WeekendRace.CanRetryQueue(sent, sent + Qpc.Milliseconds(5999)));
        Assert.True(WeekendRace.CanRetryQueue(sent, sent + Qpc.Milliseconds(6000)));
    }

    [LocalReplay]
    public void ResultProfileWinsOverTheDimmedResultAndHasItsOwnCloseTarget()
    {
        using var profile = Load("profile");
        using var result = Load("result");
        using var profileWithWorkshop = Load("profile-with-workshop");
        var points = Marker("standings");
        Assert.True(WeekendVision.HasRaceResultProfile(profile));
        Assert.True(WeekendVision.HasRaceResultProfile(profileWithWorkshop));
        Assert.False(WeekendVision.HasResultConfirm(points, profile));
        Assert.Equal(new ScreenPoint(1166, 88), new WeekendScreen(default, WeekendPhase.ResultProfile, points).ContinueAfterRace);

        Assert.False(WeekendVision.HasRaceResultProfile(result));
        Assert.True(WeekendVision.HasResultConfirm(points, result));
        Assert.True(WeekendVision.HasResultConfirm(Marker(), result));
        Assert.Equal(new ScreenPoint(1145, 681), WeekendVision.ReadRaceRecoveryExit(result));
        Assert.Equal(new ScreenPoint(1166, 88), WeekendVision.ReadRaceRecoveryExit(profile));
        using var sunday = Load("result-20261213", "2026-12-13");
        Assert.True(WeekendVision.HasResultConfirm(Marker(), sunday));
        Assert.Equal(new ScreenPoint(1145, 681), WeekendVision.ReadRaceRecoveryExit(sunday));
        Assert.Equal(new ScreenPoint(1145, 681), new WeekendScreen(default, WeekendPhase.Result, points).ContinueAfterRace);

        foreach (string page in new[] { "lobby", "hall", "loading", "result-without-confirm" })
        {
            using var negative = Load(page);
            Assert.False(WeekendVision.HasRaceResultProfile(negative));
            Assert.False(WeekendVision.HasResultConfirm(points, negative));
            Assert.Null(WeekendVision.ReadRaceRecoveryExit(negative));
        }
    }

    [LocalReplay]
    public void SnowLobbyRetainsItsStartButtonWhenTheTitleScoreDrops()
    {
        using var snow = Load("snow-lobby");
        using var glare = Load("snow-glare");
        using var loading = Load("loading");
        using var result = Load("result");
        Assert.True(WeekendVision.HasOldRaceLobby(snow));
        Assert.True(WeekendVision.HasOldRaceLobby(glare));
        Assert.False(WeekendVision.HasOldRaceLobby(loading));
        Assert.False(WeekendVision.HasOldRaceLobby(result));
        Assert.True(new WeekendScreen(default, WeekendPhase.Lobby, Marker(), LegacyStartVisible: true).HasMatchButton);
    }

    [Fact]
    public void QuotaGuardOnlyConfirmsUnchangedGreenForeground()
    {
        using var before = new Mat(20, 25, MatType.CV_8UC4, new Scalar(144, 91, 14, 255));
        using var after = new Mat(20, 25, MatType.CV_8UC4, new Scalar(220, 220, 220, 255));
        var roi = new Rect(0, 0, 25, 20);
        Cv2.Rectangle(before, new Rect(7, 5, 4, 10), new Scalar(14, 235, 45, 255), -1);
        Cv2.Rectangle(after, new Rect(7, 5, 4, 10), new Scalar(30, 198, 59, 255), -1);
        Assert.True(WeekendRace.SameGreenDigits(before, after, roi));
        Cv2.Rectangle(after, new Rect(13, 5, 4, 10), new Scalar(30, 198, 59, 255), -1);
        Assert.False(WeekendRace.SameGreenDigits(before, after, roi));
    }

    [RoofReplay]
    public void TallRoofRequiresTheNearForegroundFaceAndCap()
    {
        using var near = LoadRoof("tall-step-near");
        using var approach = LoadRoof("tall-step-approach");
        using var other = LoadRoof("other-tall-step");
        Assert.InRange(RaceAvoidance.FindTallRoof(near, 600) ?? 0, 720, 825);
        Assert.InRange(RaceAvoidance.FindTallRoof(approach, 600) ?? 0, 825, 900);
        Assert.InRange(RaceAvoidance.FindTallRoof(other, 600) ?? 0, 825, 900);
        foreach (string name in new[] { "too-far", "room-floor", "open-floor", "already-under" })
        {
            using var frame = LoadRoof(name);
            Assert.Null(RaceAvoidance.FindTallRoof(frame, 600));
        }
    }

    [RoofReplay]
    public void CurvedEaveGapMatchesTheRealDropButNotTheRoomOrGreenTrack()
    {
        foreach (string name in new[] { "gap-approach", "gap-near" })
            Assert.True(IsGap(name), name);
        foreach (string name in new[] { "gap-before", "room-floor", "open-floor", "green-track", "continuous-blue-lane" })
            Assert.False(IsGap(name), name);

        static bool IsGap(string name)
        {
            using var rgb = Cv2.ImRead(Path.Combine(RoofFramesDirectory()!, name + ".jpg"), ImreadModes.Color);
            using var rgba = new Mat();
            Cv2.CvtColor(rgb, rgba, ColorConversionCodes.BGR2RGBA);
            return RaceAvoidance.FindRoofGap(rgba, 600);
        }
    }

    [RoofReplay]
    public void RealAdmissionDialogIsNotAnUnconfirmedLobbyAtAnyCountdown()
    {
        foreach (string name in new[] { "admission-19", "admission-15", "admission-6" })
            Assert.True(Admission(name), name);
        Assert.False(Admission("admission-lobby"));
        Assert.False(Admission("admission-loading"));
        long requested = Qpc.Milliseconds(1000), admitted = Qpc.Milliseconds(7000);
        Assert.False(WeekendRace.CanRetryQueue(requested, Qpc.Milliseconds(28_000), admitted));
        Assert.True(WeekendRace.CanRetryQueue(requested, Qpc.Milliseconds(52_000), admitted));
        Assert.False(WeekendRace.CanRetryQueue(requested, Qpc.Milliseconds(70_000), admitted, Qpc.Milliseconds(29_000)));

        static bool Admission(string name)
        {
            using var image = Cv2.ImRead(Path.Combine(RoofFramesDirectory()!, name + ".jpg"), ImreadModes.Color);
            using var rgba = new Mat();
            Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
            return WeekendVision.HasRaceAdmission(rgba);
        }
    }

    [Fact]
    public void TripleSkateKeepsThreeSeparateJumpEdgesAndDropsOnlyOntoConfirmedGapFooting()
    {
        long now = Qpc.Milliseconds(10_000);
        var frame = new FrameStamp(1, 1, now);
        var jump = RaceTripleSkate.TriplePlan(frame, now);
        Assert.Equal(new[] { 0, 145, 290 }.Select(x => now + Qpc.Milliseconds(x)),
            jump.Steps.Select(step => step.Due));
        Assert.All(jump.Steps, step => Assert.Equal((1090, 630), (step.X, step.Y)));
        Assert.Equal(2, jump.Finger);
        Assert.Equal(1, RaceTripleSkate.SlidePlan(frame, now).Finger);
        Assert.False(RaceTripleSkate.AllowsSlide(Qpc.Milliseconds(1000), true, false));
        Assert.True(RaceTripleSkate.AllowsSlide(Qpc.Milliseconds(335), true, true));
        Assert.False(RaceTripleSkate.AllowsSlide(Qpc.Milliseconds(300), true, true));
        Assert.True(RaceTripleSkate.AllowsSlide(Qpc.Milliseconds(430), false, false));
    }

    [RoofReplay]
    public void LandingDeckDoesNotConfuseTheUnbridgedRoofGapForGround()
    {
        using var land = LoadRoof("landing-solid");
        using var gap = LoadRoof("gap-near");
        Assert.True(RaceAvoidance.HasLandingDeck(land, 600));
        Assert.False(RaceAvoidance.HasLandingDeck(gap, 600));
    }

    private const string RoofFrames = "tests/fixtures/evidence/2026-12-13/race-tall-roof";
    private static string? RoofFramesDirectory()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, RoofFrames);
            if (Directory.Exists(path)) return path;
        }
        return null;
    }

    private sealed class RoofReplayAttribute : FactAttribute
    {
        public RoofReplayAttribute()
        {
            if (RoofFramesDirectory() is null)
                Skip = "缺少本地夜图高屋顶录像。";
        }
    }

    private static Mat LoadRoof(string name) =>
        Cv2.ImRead(Path.Combine(RoofFramesDirectory()!, name + ".jpg"), ImreadModes.Grayscale);

    [Fact]
    public void SuperStartRepeatsForFiveSecondsWithoutWaitingForGo()
    {
        var burst = new RaceOpeningBurst();
        long start = Qpc.Milliseconds(1000);
        Assert.True(burst.Start(start));
        Assert.True(burst.CanTap(WeekendPhase.Respawn, false, start, start));
        burst.Tapped(start);
        long shortDelay = start + Qpc.Milliseconds(50);
        Assert.False(burst.CanTap(WeekendPhase.Ready, false, shortDelay, shortDelay));
        long almostDone = start + Qpc.Milliseconds(4900);
        Assert.True(burst.CanTap(WeekendPhase.Race, true, almostDone, almostDone));
        Assert.False(burst.CanTap(WeekendPhase.Respawn, true, almostDone, almostDone));
        Assert.False(burst.CanTap(WeekendPhase.Result, true, almostDone, almostDone));
        Assert.False(burst.CanTap(WeekendPhase.Race, true, start, almostDone));
        Assert.False(burst.Start(almostDone));
        long end = start + Qpc.Milliseconds(5000);
        Assert.False(burst.CanTap(WeekendPhase.Race, true, end, end));
        burst.Reset();
        Assert.True(burst.Start(end));
    }

    [LocalReplay]
    public void OpeningWaitsForTheActualGoFrameInsteadOfEarlierCountdown()
    {
        using var pre = Load("opening-pre");
        using var ready = Load("opening-ready");
        using var one = Load("opening-count-one");
        using var go = Load("opening-go");
        using var racing = Load("opening-racing");
        using var nightReady = Load("opening-night-ready");
        using var nightGo = Load("opening-night-go");
        using var nightAfter = Load("opening-night-after");
        using var lowSpecGo = Load("opening-152-night-go");
        using var lowSpecFade = Load("opening-152-night-fade");
        using var lowSpecBefore = Load("opening-152-night-before");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "assets", "weekend-race", "opening-label.png")))
            root = root.Parent;
        Assert.NotNull(root);
        using var cue = RaceOpeningCue.TryLoad(Path.Combine(root.FullName, "assets"));
        Assert.NotNull(cue);
        Assert.False(cue.HasLaunchLabel(pre));
        Assert.True(cue.HasLaunchLabel(ready));
        Assert.True(cue.HasLaunchLabel(one));
        Assert.False(cue.HasGoCue(pre));
        Assert.False(cue.HasGoCue(ready));
        Assert.False(cue.HasGoCue(one));
        Assert.True(cue.HasGoCue(go));
        Assert.False(cue.HasGoCue(racing));
        Assert.True(cue.HasLaunchLabel(nightReady));
        Assert.False(cue.HasGoCue(nightReady));
        Assert.True(cue.HasGoCue(nightGo));
        Assert.False(cue.HasGoCue(nightAfter));
        Assert.False(cue.HasGoCue(lowSpecBefore));
        Assert.True(cue.HasGoCue(lowSpecGo));
        Assert.True(cue.HasGoCue(lowSpecFade));
    }

    [LocalReplay]
    public void LoadingGridProtectsAdmittedPlayersButNotBlankFramesOrLobby()
    {
        using var waiting = Load("long-load-grid");
        using var black = Load("long-load-black");
        using var lobby = Load("snow-lobby");
        using var result = Load("result");
        Assert.True(WeekendVision.IsRaceLoadingGrid(waiting));
        Assert.False(WeekendVision.IsRaceLoadingGrid(black));
        Assert.False(WeekendVision.IsRaceLoadingGrid(lobby));
        Assert.False(WeekendVision.IsRaceLoadingGrid(result));
        long load = Qpc.Milliseconds(60000);
        Assert.True(WeekendRace.EntryWaitExpired(0, 0, Qpc.Milliseconds(30000), false));
        Assert.False(WeekendRace.EntryWaitExpired(0, load, Qpc.Milliseconds(90000), false));
        Assert.True(WeekendRace.EntryWaitExpired(0, load, Qpc.Milliseconds(151000), true));
    }

    private static WeekendScores Marker(params string[] names) => new(names.ToHashSet(), []);

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            const string local = "tests/fixtures/evidence/2026-12-12/race-settlement";
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root is not null && !Directory.Exists(Path.Combine(root.FullName, local)))
                root = root.Parent;
            if (root is null || new[] { "profile", "profile-with-workshop", "result", "lobby", "hall", "loading", "result-without-confirm", "snow-lobby", "snow-glare", "opening-pre", "opening-ready", "opening-count-one", "opening-go", "opening-racing", "opening-night-ready", "opening-night-go", "opening-night-after", "opening-152-night-go", "opening-152-night-fade", "opening-152-night-before", "long-load-black", "long-load-grid" }.Any(name =>
                    !File.Exists(Path.Combine(root.FullName, local, name + ".png"))) ||
                !File.Exists(Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-13/race-settlement/result-20261213.png")))
                Skip = "Local real-device race settlement frames are not installed.";
        }
    }

    private static Mat Load(string name, string day = "2026-12-12")
    {
        string relative = Path.Combine("tests", "fixtures", "evidence", day, "race-settlement", name + ".png");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        using var bgr = Cv2.ImRead(Path.Combine(root.FullName, relative));
        return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
    }
}
