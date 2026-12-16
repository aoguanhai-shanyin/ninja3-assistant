using OpenCvSharp;
using System.Text.Json;

namespace Ninja3Worker;

internal static class SimulationReplay
{
    private static TouchPlan Tap(FrameStamp frame, int finger, int delay, int slack, int release)
    {
        long due = frame.CapturedAt + Qpc.Milliseconds(delay);
        long deadline = due + Qpc.Milliseconds(slack);
        long releaseAt = frame.CapturedAt + Qpc.Milliseconds(release);
        return new(frame, Qpc.Now, releaseAt, finger, false,
            [new TouchStep(100, 100, due, deadline, releaseAt, delay == 0)]);
    }

    public static async Task<object> Verify()
    {
        VerifyRosterScrollPosition();
        VerifyFamilyWarRules();
        VerifyFamilyBossRewardButton();
        VerifyFamilyBossWeeklyFlow();
        VerifyBountyAltName();
        await SlowSdk();
        await ExpiryAtSdkBoundary();
        await VerifyAdditionalWeapon();
        await SceneChange();
        await ContinuousMovement();
        await ReleaseFailure();
        await RetryActivities();
        await RetryActivities(failBountyStatus: true);
        await RecheckActivities();
        await StayOnlineAcrossReset();
        await YieldBetweenActivities();
        await YieldBetweenActivities(deadlinesDue: true);
        await YieldBetweenActivities(deadlinesDue: true, background: true);
        await RecoverCapture();
        await VerifyOcrRequestLifecycle();
        var captureRates = await VerifyAdaptiveCapture();
        var configuredCapture = await VerifyConfiguredCapture();
        await using var ocr = new OcrQueue(simulatedDelayMs: 150);
        using var policy = new SimulatedFrames(45, ocr);
        using var touch = new TouchLoop(new MockTouch());
        using var loop = new FrameLoop(policy, policy, touch);
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(100);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        await touch.Pause().WaitAsync(TimeSpan.FromSeconds(3));
        Check(loop.Fault is null, $"frame loop fault: {loop.Fault}");
        var metrics = ProtocolJson.ToElement(loop.Metrics());
        Check(metrics.GetProperty("replaced").GetInt64() > 0, "slow inference did not replace pending frames");
        Check(metrics.GetProperty("frameBuffers").GetInt32() == 3, "overloaded capture must reuse three frame buffers");
        var ocrMetrics = ProtocolJson.ToElement(ocr.Metrics());
        Check(ocrMetrics.GetProperty("dropped").GetInt64() > 0, "slow OCR did not replace pending requests");
        return new { verified = true, captureRates, configuredCapture, overloaded = metrics, ocr = ocrMetrics };
    }

    private sealed class CaptureRateProbe : IFrameSource, IFramePolicy
    {
        public int Requested = FrameLoop.MenuRate;
        public int Frames;
        public int CaptureRate => Volatile.Read(ref Requested);
        public void Capture(Span<byte> pixels) => Interlocked.Increment(ref Frames);
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) { }
    }

    private static async Task<object> VerifyAdaptiveCapture()
    {
        var probe = new CaptureRateProbe();
        using var touch = new TouchLoop(new MockTouch());
        using var loop = new FrameLoop(probe, probe, touch);
        await touch.Initialized;
        await Task.Delay(140);
        int beginning = Volatile.Read(ref probe.Frames);
        await Task.Delay(600);
        int menu = Volatile.Read(ref probe.Frames) - beginning;
        Volatile.Write(ref probe.Requested, FrameLoop.FullRate);
        await Task.Delay(140);
        beginning = Volatile.Read(ref probe.Frames);
        await Task.Delay(600);
        int battle = Volatile.Read(ref probe.Frames) - beginning;
        Check(loop.Fault is null && menu is >= 5 and <= 16 && battle >= menu * 2,
            $"adaptive capture did not switch from menu to battle: {menu} vs {battle} frames");
        return new { menu, battle };
    }

    private sealed class ConfiguredCaptureProbe : IFrameSource, IFramePolicy
    {
        public int Requested;
        public int Frames;
        public CaptureContext CaptureMode => (CaptureContext)Volatile.Read(ref Requested);
        public void Capture(Span<byte> pixels) => Interlocked.Increment(ref Frames);
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch)
        {
            if (CaptureMode == CaptureContext.Work)
                new GameScreen(stamp, GameScene.Home).TapAt(new(100, 100), touch);
        }
    }

    private static async Task<object> VerifyConfiguredCapture()
    {
        var rates = CaptureRates.Default;
        var custom = new CaptureRates(7, 21, 41);
        Check(rates == new CaptureRates(1, 20, 60) && custom.For(CaptureContext.Work) == 7 &&
            custom.For(CaptureContext.RegionalWatch) == 21 && custom.For(CaptureContext.Combat) == 41,
            "capture rates must resolve independently for all configured modes");
        var probe = new ConfiguredCaptureProbe();
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(probe, probe, touch, rates);
        Check(loop.TargetCaptureRate == 1, "configured work rate must be active at startup");
        await Await(() => device.UpCount > 0, 3_000, "normal tap must complete at 1 FPS");
        int work = await CountFrames(1150);
        Check(work is >= 1 and <= 2, $"1 FPS work capture delivered {work} frames in 1150 ms");
        Check(ProtocolJson.ToElement(loop.Metrics()).GetProperty("frameBuffers").GetInt32() == 1,
            "1 FPS capture with immediate recognition should reuse its first frame buffer");
        Volatile.Write(ref probe.Requested, (int)CaptureContext.RegionalWatch);
        await Await(() => loop.TargetCaptureRate == 20, 2_000, "regional capture did not switch to 20 FPS");
        int firstWatch = Volatile.Read(ref probe.Frames);
        await Await(() => Volatile.Read(ref probe.Frames) > firstWatch, 550,
            "faster capture waited out the previous 1 FPS period");
        int regionalWatch = await CountFrames(650);
        Check(regionalWatch is >= 8 and <= 20, $"20 FPS regional capture delivered {regionalWatch} frames in 650 ms");
        Volatile.Write(ref probe.Requested, (int)CaptureContext.Combat);
        await Await(() => loop.TargetCaptureRate == 60, 1_500, "battle capture did not switch to 60 FPS");
        int combat = await CountFrames(650);
        Check(combat >= regionalWatch * 2 && combat <= 53, $"combat cadence did not increase: {regionalWatch} vs {combat}");
        Volatile.Write(ref probe.Requested, (int)CaptureContext.Work);
        await Await(() => loop.TargetCaptureRate == 1, 1_500, "capture did not return to the work cadence");
        await touch.Pause().WaitAsync(TimeSpan.FromSeconds(2));
        Check(touch.Resume(), "1 FPS capture did not resume");
        using var screenshot = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Check((await loop.Snapshot(screenshot.Token)).Length == FrameLoop.BufferSize,
            "snapshot failed to capture a fresh frame at 1 FPS");
        Check(loop.Fault is null && touch.Fault is null, "configured capture produced a frame or touch error");
        return new { work, regionalWatch, combat, touchAtOneFps = true, wokeForFasterCapture = true, snapshotAtOneFps = true };

        async Task<int> CountFrames(int ms)
        {
            int before = Volatile.Read(ref probe.Frames);
            await Task.Delay(ms);
            return Volatile.Read(ref probe.Frames) - before;
        }

        static async Task Await(Func<bool> reached, int timeoutMs, string failure)
        {
            long until = Qpc.Now + Qpc.Milliseconds(timeoutMs);
            while (!reached() && Qpc.Now < until) await Task.Delay(10);
            Check(reached(), failure);
        }
    }

    private static void VerifyFamilyWarRules()
    {
        var saturday = new DateTimeOffset(2026, 11, 28, 20, 0, 0, TimeSpan.FromHours(8));
        Check(FamilyWarSchedule.ActiveOrNextStart(saturday.AddSeconds(-1)) == saturday &&
            FamilyWarSchedule.ActiveOrNextStart(saturday.AddMinutes(1)) == saturday &&
            FamilyWarSchedule.NextStart(saturday) == saturday.AddDays(1) &&
            FamilyWarSchedule.NextStart(saturday.AddDays(1).ToUniversalTime()) == saturday.AddDays(7),
            "family war did not schedule both appearances at 20:00 Beijing time");
        Check(FamilyWarSchedule.ReadCountdown("00:05") == 5 &&
            FamilyWarSchedule.ReadCountdown("0分05秒") == 5 &&
            FamilyWarSchedule.ReadCountdown("1分钟53秒") == 113 &&
            FamilyWarSchedule.ReadCountdown("5秒") == 5 &&
            FamilyWarSchedule.ReadCountdown("剩余") is null &&
            FamilyWarSchedule.ReadCountdown("00:60") is null &&
            FamilyWarSchedule.CanFill(true, 5, true, false) &&
            !FamilyWarSchedule.CanFill(true, 6, true, false) &&
            !FamilyWarSchedule.CanFill(true, 0, true, false) &&
            !FamilyWarSchedule.CanFill(true, 5, false, false) &&
            !FamilyWarSchedule.CanFill(true, 5, true, true) &&
            !FamilyWarSchedule.CanFill(false, 5, true, false) &&
            !FamilyWarSchedule.CanFill(true, null, true, false),
            "battlefield autofill must independently respect its switch, occupancy, and last five seconds");
    }

    private static void VerifyFamilyBossRewardButton()
    {
        OcrQueue.Word[] words = [new("可以领取奖励", 651, 465, 118, 22), new("领取奖励", 438, 591, 73, 23)];
        using var rgba = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(21, 35, 59, 255));
        Cv2.Rectangle(rgba, new Rect(411, 582, 126, 41), new Scalar(252, 209, 81, 255), -1);
        Cv2.Rectangle(rgba, new Rect(455, 596, 32, 12), new Scalar(65, 43, 19, 255), -1);
        using var evidence = rgba.CvtColor(ColorConversionCodes.RGBA2BGRA);
        using var current = evidence.Clone();
        Check(FamilyBoss.FindRewardButton(words, evidence, current, rgba) == new ScreenPoint(474, 602),
            "the family boss reward hint must not displace the usable button");
        Check(FamilyBoss.FindRewardButton(words[..1], evidence, current, rgba) is null,
            "a family boss reward hint alone must not send a click");
        Cv2.Rectangle(rgba, new Rect(410, 582, 127, 41), Scalar.Gray, -1);
        Check(FamilyBoss.FindRewardButton(words, evidence, current, rgba) is null,
            "a disabled family boss reward button must not send a click");
    }

    private static void VerifyFamilyBossWeeklyFlow()
    {
        using var rgba = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(21, 35, 59, 255));
        Cv2.Rectangle(rgba, new Rect(403, 582, 142, 41), new Scalar(252, 209, 81, 255), -1);
        Cv2.Rectangle(rgba, new Rect(455, 596, 32, 12), new Scalar(65, 43, 19, 255), -1);
        Cv2.Rectangle(rgba, new Rect(400, 306, 100, 12), Scalar.White, -1);
        using var evidence = rgba.CvtColor(ColorConversionCodes.RGBA2BGRA);
        OcrQueue.Word[] create = [new("奖励已领取", 390, 300, 292, 27), new("创建队伍", 436, 591, 76, 23)];
        Check(FamilyBoss.FindCreateButton(create, evidence, evidence, rgba) == new ScreenPoint(474, 602),
            "a claimed reward must not block the next usable family boss Create Team button");
        Cv2.Rectangle(rgba, new Rect(403, 582, 142, 41), Scalar.Gray, -1);
        Check(FamilyBoss.FindCreateButton(create, evidence, evidence, rgba) is null,
            "a disabled Create Team button must not be clicked");

        bool Limited(string text) => FamilyBoss.FindWeeklyLimit([new(text, 390, 300, 292, 27)], evidence, evidence);
        Check(Limited("本周家族首领挑战次数已用完") && Limited("本周无法再创建队伍") && Limited("本周剩余挑战次数：０") &&
            !Limited("本周奖励领取次数已用完") && !Limited("奖励已领取") && !Limited("本周挑战次数：0/10") &&
            !Limited("队伍人数不足") && !Limited("今日已领取"),
            "weekly completion requires explicit game evidence that further challenges or team creation are unavailable");

        var reset = new DateTimeOffset(2026, 11, 29, 5, 0, 0, TimeSpan.FromHours(8));
        Check(FamilyBoss.NextWeek(reset.AddSeconds(-1)) == reset && FamilyBoss.NextWeek(reset) == reset.AddDays(7),
            "family boss must recheck on the next weekly boundary, not the next day");
    }

    private static void VerifyBountyAltName()
    {
        var words = BountyRosterPage.PlaceNames([new("小", 12, 36, 18, 24), new("号", 30, 36, 18, 24)]);
        Check(words.All(word => word.Y == 120) && words[0].X < words[1].X &&
            BountyRosterPage.MatchesExactName("小号", string.Concat(words.Select(word => word.Text))),
            "roster OCR must restore positions and reconstruct split nickname glyphs");
        Check(!BountyRosterPage.MatchesExactName("小号", "小号二") &&
            !BountyRosterPage.MatchesExactName("小号A", "小号a") &&
            !BountyRosterPage.MatchesExactName("小号A", "小号Ａ") &&
            !BountyRosterPage.MatchesExactName("小号", ""), "only the full exact nickname may be invited");
    }

    private static async Task VerifyOcrRequestLifecycle()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1100);
        using var image = new Mat(32, 48, MatType.CV_8UC4, Scalar.Black);
        var first = new FrameStamp(1, 1, Qpc.Now - Qpc.Milliseconds(900));
        ocr.Submit(first, "slow-menu", image);
        Check(!ocr.RequestExpired(first, Qpc.Now, 850), "queued OCR expired before the unchanged menu could use it");
        var result = await Read(first, new(2, 1, Qpc.Now));
        Check(result?.Region == "slow-menu" && ocr.RequestExpired(first, Qpc.Now, 850),
            "a slow OCR result did not keep the original frame/evidence pair");

        var stale = new FrameStamp(3, 1, Qpc.Now - Qpc.Milliseconds(900));
        var next = new FrameStamp(4, 2, Qpc.Now - Qpc.Milliseconds(900));
        ocr.Submit(stale, "old-menu", image);
        ocr.Submit(next, "new-menu", image);
        Check(ocr.RequestExpired(stale, Qpc.Now, 850) && !ocr.RequestExpired(next, Qpc.Now, 850),
            "an old screen kept a request after being superseded");
        Check((await Read(next, new(5, 2, Qpc.Now)))?.Region == "new-menu",
            "OCR for the previous scene displaced the next scene");

        async Task<OcrQueue.Result?> Read(FrameStamp sent, FrameStamp current)
        {
            long deadline = Qpc.Now + Qpc.Milliseconds(5000);
            while (Qpc.Now < deadline)
            {
                if (ocr.TakeConfirmed(current, item => item.Frame == sent) is { } confirmed) return confirmed;
                await Task.Delay(20);
            }
            return null;
        }
    }

    private static void VerifyRosterScrollPosition()
    {
        using var first = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(20, 20, 20, 255));
        using var moved = first.Clone();
        Cv2.Rectangle(first, new Rect(830, 110, 60, 52), new Scalar(130, 130, 130, 255), -1);
        Cv2.Rectangle(moved, new Rect(830, 410, 60, 52), new Scalar(130, 130, 130, 255), -1);
        var before = BountyRosterPage.ReadStableScrollPosition(first, first);
        var after = BountyRosterPage.ReadStableScrollPosition(moved, moved);
        Check(before is not null && after is not null && !BountyRosterPage.SameScrollPosition(before, after),
            "offline roster movement was mistaken for the top of the list");
        Check(BountyRosterPage.ReadStableScrollPosition(first, moved) is null,
            "moving roster was accepted as a stable scroll position");
    }

    private static async Task VerifyAdditionalWeapon()
    {
        ScreenPoint extra = new(745, 630);
        foreach (int age in new[] { 0, 60, 210 })
        {
            var combat = new BountyBattle();
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            Check(touch.TryStamp(1, out var setup), "unable to stamp weapon setup");
            // Age the entire pair. Backdating only the second capture would test
            // an out-of-order frame instead of the 200 ms freshness boundary.
            combat.Update(new(setup with { CapturedAt = setup.CapturedAt - Qpc.Milliseconds(age) },
                BountyTerrain.Unconfirmed, null), touch);
            Check(touch.TryStamp(2, out var fresh), "unable to stamp weapon frame");
            var frame = fresh with { CapturedAt = fresh.CapturedAt - Qpc.Milliseconds(age) };
            combat.Update(new(frame, BountyTerrain.Boss, null, AdditionalWeapon: extra), touch);
            await Task.Delay(225);
            await touch.Pause();
            // The scene's recognized skill can use the fresh frame; absent outer
            // HUD evidence must never produce two blind weapon touches.
            ScreenPoint[] expected = age < 200 ? [extra] : [];
            Check(device.Presses.SequenceEqual(expected), $"weapon frame age {age}ms executed {string.Join(", ", device.Presses)}");
        }
    }

    public static async Task<object> VerifyPreset(string before, string after, string assets)
    {
        using var prior = Cv2.ImRead(before, ImreadModes.Color);
        using var next = Cv2.ImRead(after, ImreadModes.Color);
        Check(prior.Size() == new Size(FrameLoop.Width, FrameLoop.Height) &&
            next.Size() == prior.Size(), "preset replay requires two 1280×720 frames");
        Check(PresetSwitch.IsVisible(prior, rgba: false) && !PresetSwitch.IsVisible(next, rgba: false),
            "preset replay labels do not match the two screens");
        var device = new MockTouch();
        var source = new TwoFrameReplay(ToCapture(prior), ToCapture(next), device);
        await using var ocr = new OcrQueue(assets);
        using var policy = new PresetConfirmation(ocr);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(source, policy, touch);
        var completed = await Task.WhenAny(policy.Completion, Task.Delay(4500));
        Check(loop.Fault is null, $"preset replay fault: {loop.Fault}");
        Check(completed == policy.Completion && await policy.Completion, "preset was not confirmed");
        await touch.Pause();
        Check(device.DownCount == 1 && device.UpCount == 1, "preset replay did not dispatch exactly one tap");
        return new { verified = true, presses = device.DownCount, releases = device.UpCount };

    }

    public static async Task<object> VerifyMonthly(string before, string after, string assets)
    {
        using var prior = Cv2.ImRead(before, ImreadModes.Color);
        using var next = Cv2.ImRead(after, ImreadModes.Color);
        Check(prior.Size() == new Size(FrameLoop.Width, FrameLoop.Height) &&
            next.Size() == prior.Size(), "monthly replay requires two 1280×720 frames");
        var device = new MockTouch();
        var source = new TwoFrameReplay(ToCapture(prior), ToCapture(next), device);
        await using var ocr = new OcrQueue(assets);
        using var monthly = new MonthlySignIn(assets, ocr);
        using var preset = new PresetConfirmation(ocr, monthly);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(source, preset, touch);
        SignInDecision outcome = await monthly.Completion.WaitAsync(TimeSpan.FromSeconds(8));
        Check(loop.Fault is null, $"monthly replay fault: {loop.Fault}");
        await touch.Pause();
        Check(device.DownCount == 1 && device.UpCount == 1, "claim must be dispatched exactly once");
        Check(outcome == new SignInDecision(SignInAction.Complete, 7), "new frame did not confirm the seventh sign-in");
        return new { verified = true, presses = device.DownCount, releases = device.UpCount, outcome };
    }

    public static async Task<object> VerifyInvite(string home, string invite, string assets)
    {
        byte[][] frames = ReadFrames(home, invite);
        BountySocialGoal sender = BountySocialGoal.None;
        int acceptedX = await Verify('A', BountySocialGoal.Both, true);
        BountySocialGoal other = sender == BountySocialGoal.Friend ? BountySocialGoal.Family : BountySocialGoal.Friend;
        int rejectedX = await Verify('B', BountySocialGoal.Both, false);
        int wrongSourceX = await Verify('A', other, false);
        return new { verified = true, sender, acceptedX, rejectedX, wrongSourceX };

        async Task<int> Verify(char permitted, BountySocialGoal sources, bool shouldAccept)
        {
            var device = new MockTouch();
            await using var ocr = new OcrQueue(assets);
            using var policy = new InvitationReplayPolicy(new TaskMenuNavigation(assets, ocr, invite =>
            {
                sender = invite.Source;
                return invite.Grade == permitted && (sources & invite.Source) != 0;
            }));
            using var touch = new TouchLoop(device);
            using var guard = new PresetConfirmation(ocr, policy, systemAssets: assets);
            using var loop = new FrameLoop(new InvitationReplaySource(frames), guard, touch);
            var until = DateTime.UtcNow.AddSeconds(4);
            while (device.UpCount == 0 && loop.Fault is null && DateTime.UtcNow < until)
                await Task.Delay(15);
            await touch.Pause();
            Check(loop.Fault is null && device.DownCount == 1 && device.UpCount == 1,
                $"invite replay expected one tap, fault={loop.Fault}");
            int x = device.Presses.Single().X;
            Check(shouldAccept ? x is > 730 and < 885 : x is > 390 and < 550,
                $"expected invite response for permitted level {permitted}, received x={x}");
            return x;
        }
    }

    private sealed class InvitationReplaySource(byte[][] frames) : IFrameSource
    {
        private int captured;
        public void Capture(Span<byte> buffer) => frames[captured++ < 12 ? 0 : 1].CopyTo(buffer);
    }

    private sealed class InvitationReplayPolicy(TaskMenuNavigation navigation) : IFramePolicy, IDisposable
    {
        public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels) => navigation.Recognize(frame, pixels);
        public void Decide(FrameStamp frame, TouchLoop touch) => navigation.ReturnToHome(frame, touch);
        public void Dispose() => navigation.Dispose();
    }

    public static async Task<object> VerifyFree(string before, string after, string assets, FreeDailyKind kind)
    {
        using var prior = Cv2.ImRead(before, ImreadModes.Color);
        using var next = Cv2.ImRead(after, ImreadModes.Color);
        Check(prior.Size() == new Size(FrameLoop.Width, FrameLoop.Height) &&
            next.Size() == prior.Size(), "free task replay requires two 1280×720 frames");
        using var reader = new GameScreenReader(assets, freeAttempts: true);
        GameScreen offer = reader.ReadBgr(new(1, 1, Qpc.Now), prior);
        GameScreen cooldown = reader.ReadBgr(new(2, 1, Qpc.Now), next);
        Check(offer.FreeAttempt is not null && cooldown.FreeAttempt is null,
            $"free button replay did not distinguish offer and cooldown: {offer.Scene}, {cooldown.Scene}");

        var device = new MockTouch();
        var source = new TwoFrameReplay(ToCapture(prior), ToCapture(next), device);
        await using var ocr = new OcrQueue(assets);
        using var daily = new DailySequence(_ => { });
        daily.Add(kind.ToString(), () =>
        {
            var routine = new FreeDailyAttempt(assets, ocr, kind);
            return new(routine, routine, routine.Completion, () => { });
        });
        using var preset = new PresetConfirmation(ocr, daily);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(source, preset, touch);
        Task finished = daily.Completion;
        Task completed = await Task.WhenAny(finished, Task.Delay(8000));
        Check(loop.Fault is null, $"free task replay fault: {loop.Fault}");
        Check(completed == finished, $"free task completion not confirmed: {kind}");
        await finished;
        await touch.Pause();
        Check(device.DownCount == 1 && device.UpCount == 1, "free attempt must be dispatched exactly once");
        return new { verified = true, kind, presses = device.DownCount, releases = device.UpCount };
    }

    public static async Task<object> VerifyLimited(string claimable, string reward, string claimed, string assets)
    {
        using var a = Cv2.ImRead(claimable);
        using var b = Cv2.ImRead(reward);
        using var c = Cv2.ImRead(claimed);
        var device = new MockTouch();
        byte[][] sequence = [ToCapture(a), ToCapture(b), ToCapture(c)];
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var touch = new TouchLoop(device);
        int confirmed = 0;
        using var policy = new PresetConfirmation(ocr, new PassiveReplayPolicy(), systemAssets: assets,
            winterSignInConfirmed: () => confirmed++,
            wallClock: () => new DateTimeOffset(2026, 12, 10, 6, 0, 0, TimeSpan.Zero));
        using var loop = new FrameLoop(new StepReplay(sequence, device), policy, touch);
        bool done = await Task.Run(() => SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) >= 3, 6500));
        await touch.Pause();
        Check(loop.Fault is null && done, $"new sign-in replay failed, presses={device.DownCount}, fault={loop.Fault}");
        ScreenPoint[] points = device.Presses.ToArray();
        Check(points is [{ X: 247, Y: 375 }, { X: >= 610 and <= 670, Y: >= 620 and <= 669 }, { X: 1186, Y: 66 }],
            "the sign-in policy must claim, confirm the verified reward, and close the checked calendar");
        Check(confirmed == 1 && ocr.Submissions == 0, "verified receipt is written once without OCR");
        return new { verified = true, presses = points, ocr = ocr.Submissions };
    }

    private sealed class PassiveReplayPolicy : IFramePolicy
    {
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) { }
    }

    public static async Task<object> VerifyHouse(string collectedImage, string promptImage, string resumedImage,
        string assets)
    {
        using var collected = Cv2.ImRead(collectedImage, ImreadModes.Color);
        using var prompt = Cv2.ImRead(promptImage, ImreadModes.Color);
        using var resumed = Cv2.ImRead(resumedImage, ImreadModes.Color);
        Size size = new(FrameLoop.Width, FrameLoop.Height);
        Check(collected.Size() == size && prompt.Size() == size && resumed.Size() == size,
            "house replay requires three 1280×720 frames");
        var device = new MockTouch();
        byte[][] sequence = [ToCapture(collected), ToCapture(prompt), ToCapture(resumed)];
        await using var ocr = new OcrQueue(assets);
        using var policy = new HouseTraining(assets, ocr);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay(sequence, device), policy, touch);
        var completed = await Task.WhenAny(policy.Completion, Task.Delay(9000));
        Check(loop.Fault is null, $"house replay fault: {loop.Fault}");
        Check(completed == policy.Completion, $"house countdown not confirmed, presses={device.DownCount}");
        var finish = await policy.Completion;
        await touch.Pause();
        Check(device.DownCount == 2 && device.UpCount == 2, "house replay must claim and then continue once");
        Check(finish > DateTimeOffset.UtcNow.AddHours(20), "continued training countdown was truncated");

        using var removedDigit = new Mat(prompt, new Rect(577, 361, 12, 19));
        removedDigit.SetTo(Scalar.Black);
        byte[][] unsafePrompt = [ToCapture(prompt)];
        var rejected = new MockTouch();
        using var separatePolicy = new HouseTraining(assets, ocr);
        using var separateTouch = new TouchLoop(rejected);
        using var separateLoop = new FrameLoop(new StepReplay(unsafePrompt, rejected), separatePolicy, separateTouch);
        await Task.Delay(1250);
        await separateTouch.Pause();
        Check(rejected.DownCount == 0 && separateLoop.Fault is null, "house replay accepted an unreadable fee");
        return new { verified = true, presses = device.DownCount, releases = device.UpCount, unreadableFee = "rejected" };
    }

    public static async Task<object> VerifyFriendRice(string inboxImage, string friendsImage, string assets)
    {
        using var inbox = Cv2.ImRead(inboxImage, ImreadModes.Color);
        using var friends = Cv2.ImRead(friendsImage, ImreadModes.Color);
        Size size = new(FrameLoop.Width, FrameLoop.Height);
        Check(inbox.Size() == size && friends.Size() == size, "friend replay requires two 1280×720 frames");
        DirectoryInfo directory = Directory.CreateTempSubdirectory("Ninja3FriendReplay-");
        try
        {
            var progress = new DailyProgress(directory.FullName, 0, directory.FullName);
            DateOnly day = DailyProgress.GameDay(DateTimeOffset.Now);
            Check(progress.ReserveRiceGifts(day, 14), "failed to prepare a one-gift allowance");
            var device = new MockTouch();
            await using var ocr = new OcrQueue(assets);
            using var policy = new FriendRice(assets, ocr, progress, day);
            using var touch = new TouchLoop(device);
            using var loop = new FrameLoop(new TwoFrameReplay(ToCapture(inbox), ToCapture(friends), device), policy, touch);
            Task completed = await Task.WhenAny(policy.Completion, Task.Delay(8000));
            Check(loop.Fault is null, $"friend replay fault: {loop.Fault}");
            Check(completed == policy.Completion, $"friend replay did not complete after {device.DownCount} taps");
            await policy.Completion;
            await touch.Pause();
            Check(device.DownCount == 2 && device.UpCount == 2, "expected one inbox close and exactly one gift");
            Check(progress.RemainingRiceGifts(day) == 0 && !progress.ReserveRiceGifts(day, 1),
                "persisted daily limit allowed an additional gift");
            return new { verified = true, presses = device.DownCount, reservedGifts = 15 };
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    public static async Task<object> VerifyPetHome(string homeImage, string runningImage, string assets)
    {
        using var home = Cv2.ImRead(homeImage, ImreadModes.Color);
        using var running = Cv2.ImRead(runningImage, ImreadModes.Color);
        Size size = new(FrameLoop.Width, FrameLoop.Height);
        Check(home.Size() == size && running.Size() == size, "pet home replay requires two 1280×720 home frames");
        Rect slot = new(90, 240, 106, 88);
        byte[] runningFrame = ToCapture(running);
        await Replay("idle home", [ToCapture(home), runningFrame], 1, true);
        await Replay("running home", [runningFrame], 0, true);

        // Keep the pet in its usual slot, but remove the surrounding home screen.
        using var unknown = new Mat(size, home.Type(), Scalar.Black);
        using var entry = new Mat(home, slot);
        using var cutout = new Mat(unknown, slot);
        entry.CopyTo(cutout);
        await Replay("entry outside home", [ToCapture(unknown)], 0, false);
        entry.SetTo(Scalar.Black);
        await Replay("covered entry on home", [ToCapture(home)], 0, false);
        return new { verified = true, homePresses = 1, runningPresses = 0, unknownPresses = 0, coveredPresses = 0 };

        async Task Replay(string scene, byte[][] frames, int expectedPresses, bool confirmsPatrol)
        {
            ReplayStep[] steps = expectedPresses == 0 ? [new(scene)] : [new(scene, 141, 280, 25), new("running home")];
            var device = new ReplayDevice(steps, frames);
            await using var ocr = new OcrQueue(simulatedDelayMs: 1); // Empty word list, as when OCR misses the label.
            using var policy = new PetPatrol(assets, ocr, "exp");
            using var touch = new TouchLoop(device);
            using var loop = new FrameLoop(device, policy, touch);
            await Task.WhenAny(policy.Completion, Task.Delay(confirmsPatrol ? 4000 : 1200));
            await touch.Pause();
            Check((loop.Fault ?? touch.Fault) is null, $"{scene} replay fault: {loop.Fault ?? touch.Fault}");
            Check(device.Index == expectedPresses, $"{scene}: expected {expectedPresses} tap(s), got {device.Index}");
            Check(policy.Completion.IsCompletedSuccessfully == confirmsPatrol && !policy.Completion.IsFaulted &&
                (policy.RecheckAt > DateTimeOffset.UtcNow) == confirmsPatrol && policy.UsedMaterials == 0,
                $"{scene}: unexpected patrol status or material charge");
        }
    }

    public static async Task<object> VerifyPet(string before, string selected, string after, string assets)
    {
        using var route = Cv2.ImRead(before, ImreadModes.Color);
        using var selectedRoute = Cv2.ImRead(selected, ImreadModes.Color);
        using var running = Cv2.ImRead(after, ImreadModes.Color);
        Size size = new(FrameLoop.Width, FrameLoop.Height);
        Check(route.Size() == size && selectedRoute.Size() == size && running.Size() == size,
            "pet replay requires three 1280×720 frames");
        byte[] selectedFrame = ToCapture(selectedRoute), runningFrame = ToCapture(running);
        var fresh = await Replay([ToCapture(route), selectedFrame, runningFrame], 2);
        var reopened = await Replay([selectedFrame, runningFrame], 1);
        var exhausted = await Replay([selectedFrame], 0, 1);
        return new { verified = true, presses = fresh.Length, start = fresh[^1], reopenedRoutePresses = reopened.Length,
            insufficientBudgetPresses = exhausted.Length };

        async Task<ScreenPoint[]> Replay(byte[][] frames, int expectedPresses, int budget = PetPatrol.DailyLimit)
        {
            var device = new MockTouch();
            await using var ocr = new OcrQueue(assets);
            using var policy = new PetPatrol(assets, ocr, "exp", budget);
            using var touch = new TouchLoop(device);
            using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
            Task completed = await Task.WhenAny(policy.Completion, Task.Delay(8000));
            Check(loop.Fault is null, $"pet replay fault: {loop.Fault}");
            Check(completed == policy.Completion, $"pet patrol not confirmed after {device.DownCount} taps");
            await policy.Completion;
            await touch.Pause();
            var presses = device.Presses.ToArray();
            Check(presses.Length == expectedPresses && device.UpCount == expectedPresses,
                $"unexpected patrol input: {string.Join(", ", presses)}");
            if (expectedPresses == 0)
                Check(policy.RecheckAt is null && policy.UsedMaterials == 0, "patrol should wait for the next game day");
            else
                Check((expectedPresses == 1 || presses[0].X == 620) &&
                    Math.Abs(presses[^1].X - 1128) <= 10 && Math.Abs(presses[^1].Y - 640) <= 15 &&
                    policy.RecheckAt > DateTimeOffset.UtcNow && policy.UsedMaterials == 2,
                    $"patrol did not confirm the cost and next check: {string.Join(", ", presses)}");
            return presses;
        }
    }

    public static async Task<object> VerifyRank(string daily, string dailyDone, string weekly, string weeklyDone, string assets)
    {
        string[] paths = [daily, dailyDone, weekly, weeklyDone];
        byte[][] frames = new byte[paths.Length][];
        GameScene[] scenes = new GameScene[paths.Length];
        using var reader = new GameScreenReader(assets, freeAttempts: true);
        for (int i = 0; i < paths.Length; i++)
        {
            using var image = Cv2.ImRead(paths[i], ImreadModes.Color);
            Check(image.Size() == new Size(FrameLoop.Width, FrameLoop.Height), "rank replay requires 1280×720 frames");
            frames[i] = ToCapture(image);
            scenes[i] = reader.ReadBgr(new(i + 1, 1, Qpc.Now), image).Scene;
        }
        var device = new MockTouch();
        await using var ocr = new OcrQueue(assets);
        using var policy = new RankRewards(assets, ocr);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
        Task completed = await Task.WhenAny(policy.Completion, Task.Delay(10000));
        Check(loop.Fault is null, $"rank replay fault: {loop.Fault}");
        Check(completed == policy.Completion,
            $"rank replay did not finish after {device.DownCount} taps: {string.Join(", ", device.Presses)}. Scenes: {string.Join(", ", scenes)}");
        await policy.Completion;
        await touch.Pause();
        Check(device.DownCount == 3 && device.UpCount == 3, "expected one daily claim, one preview transition and one weekly claim");
        return new { verified = true, presses = device.DownCount, releases = device.UpCount };
    }

    public static async Task<object> VerifyVillage(string before, string assets, string? hall, bool checkSweep, string? lockedEnd)
    {
        using var image = Cv2.ImRead(before, ImreadModes.Color);
        using var entry = hall is null ? null : Cv2.ImRead(hall, ImreadModes.Color);
        Size size = new(FrameLoop.Width, FrameLoop.Height);
        Check(image.Size() == size && (entry is null || entry.Size() == size), "village replay requires 1280×720");
        byte[][] frames = entry is null ? [ToCapture(image)] : [ToCapture(entry), ToCapture(image)];
        var device = new MockTouch();
        await using var ocr = new OcrQueue(assets);
        using var policy = new VillageSweep(assets, ocr, () => DateTimeOffset.UtcNow.AddHours(4));
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
        int expected = frames.Length + (checkSweep ? 1 : 0);
        Check(SpinWait.SpinUntil(() => device.UpCount >= expected || loop.Fault is not null, 7000) && loop.Fault is null,
            $"village did not select an eligible stage: {loop.Fault}");
        await touch.Pause();
        ScreenPoint[] presses = device.Presses.ToArray();
        Check(presses.Length == expected, "village replay received unexpected input");
        ScreenPoint? hallEntry = entry is null ? null : presses[0];
        if (hallEntry is { } card)
            Check(Math.Abs(card.X - 682) <= 6 && card.Y == 400,
                $"village did not open the visible trial card before selecting a stage: {card}");
        ScreenPoint point = presses[frames.Length - 1];
        Check(Math.Abs(point.X - 697) <= 3 && point.Y == 262, $"village did not select the rightmost cleared stage: {point}");
        ScreenPoint? sweepButton = checkSweep ? presses[^1] : null;
        if (sweepButton is { } sweep)
            Check(sweep == new ScreenPoint(895, 649), $"village did not sweep the selected stage: {sweep}");
        Check(VillageSweep.FoodReserve(null, DateTimeOffset.UtcNow) == 5, "unknown house deadline did not retain five rice balls");
        var scan = new VillageSweep.StageScan();
        // Replay stage observations across more than seven scrolls. A failed OCR read leaves stage 17 unknown.
        for (int i = 0; i < 2; i++)
        {
            Check(scan.Next(44, 48, 1162) == VillageSweep.ScanAction.Right, "unconfirmed right edge");
            scan.RememberRightSwipe(48, 1162);
        }
        for (int right = 48; right >= 5; right -= 4)
        {
            scan.Unavailable.UnionWith(Enumerable.Range(right - 4, 5).Where(stage => stage != 17));
            Check(scan.Next(right - 4, right, 1162) == VillageSweep.ScanAction.Left, "stage scan stopped early");
        }
        scan.Unavailable.UnionWith([1, 2, 3]);
        Check(scan.Next(1, 5, 1162) == VillageSweep.ScanAction.Incomplete, "unknown stage was counted as exhausted");
        scan.Unavailable.Add(17);
        Check(scan.Next(1, 5, 1162) == VillageSweep.ScanAction.Complete, "all 48 exhausted stages were not completed");
        if (lockedEnd is not null)
        {
            using var endImage = Cv2.ImRead(lockedEnd, ImreadModes.Color);
            var endDevice = new MockTouch();
            await using var endOcr = new OcrQueue(assets);
            using var endPolicy = new VillageSweep(assets, endOcr, () => DateTimeOffset.UtcNow.AddHours(4));
            using var endTouch = new TouchLoop(endDevice);
            using var endLoop = new FrameLoop(new StepReplay([ToCapture(endImage)], endDevice), endPolicy, endTouch);
            Check(SpinWait.SpinUntil(() => endDevice.Presses.Contains(new(460, 304)) ||
                    endPolicy.Completion.IsCompleted || endLoop.Fault is not null, 10000) &&
                endDevice.Presses.Contains(new(460, 304)), "locked end card did not reverse the scan");
            await endTouch.Pause();
        }
        return new { verified = true, hallEntry, stageButton = point, sweepButton, released = device.UpCount,
            exhaustedStages = scan.Unavailable.Count, unknownStage = "retained", lockedEndReversed = lockedEnd is not null };
    }

    public static async Task<object> VerifyShop(string before, string prompt, string assets, string? scroll, bool dailyBooklet = false)
    {
        using var card = Cv2.ImRead(before, ImreadModes.Color);
        using var dialog = Cv2.ImRead(prompt, ImreadModes.Color);
        using var start = scroll is null ? null : Cv2.ImRead(scroll, ImreadModes.Color);
        Size size = new(FrameLoop.Width, FrameLoop.Height);
        Check(card.Size() == size && dialog.Size() == size && (start is null || start.Size() == size),
            "coin shop replay requires 1280×720");
        bool bounty = start is not null;
        // The text labels and prices must identify the shelf items even when artwork is absent.
        if (bounty)
            Cv2.Rectangle(card, new Rect(25, 245, 1010, 215), Scalar.Black, -1);
        bool lowerButton = bounty || dailyBooklet;
        var confirm = lowerButton ? new ScreenPoint(640, 665) : new ScreenPoint(667, 538);
        byte[] first = ToCapture(card);
        byte[] prefix = start is null ? first : ToCapture(start);
        await Run(ToCapture(dialog), true);
        if (dailyBooklet)
        {
            using var hiddenDetails = dialog.Clone();
            Cv2.Rectangle(hiddenDetails, new Rect(350, 25, 585, 600), Scalar.Black, -1);
            await Run(ToCapture(hiddenDetails), true);
        }
        using var blocked = new Mat(dialog, lowerButton ? new Rect(510, 640, 100, 65) : new Rect(535, 505, 100, 65));
        if (dailyBooklet)
        {
            // The same shop frame offers the first item for magatama. Put that price on the button.
            using var otherCurrency = new Mat(card, new Rect(96, 311, 60, 47));
            Cv2.Resize(otherCurrency, blocked, blocked.Size());
        }
        else
            blocked.SetTo(Scalar.Black);
        await Run(ToCapture(dialog), false);
        return new { verified = true, shop = bounty ? "bounty" : "daily", confirm, changedDetails = dailyBooklet,
            otherCurrency = "rejected" };

        async Task Run(byte[] target, bool shouldConfirm)
        {
            byte[][] frames = bounty ? [prefix, first, target] : [first, target];
            var device = new MockTouch { ExpireOnce = bounty && shouldConfirm ? [new(152, 360), confirm] : null };
            await using var ocr = new OcrQueue(assets);
            using var policy = new CoinShop(assets, ocr, bounty);
            using var touch = new TouchLoop(device);
            using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
            int wanted = bounty ? 3 : 2;
            var until = DateTimeOffset.UtcNow.AddSeconds(8);
            while (DateTimeOffset.UtcNow < until && device.UpCount < wanted && !policy.Completion.IsCompleted)
                await Task.Delay(20);
            if (bounty && shouldConfirm && device.UpCount == wanted)
                await Task.Delay(1000); // The confirmed dialog stays on screen. It must not charge twice.
            await touch.Pause();
            Check(loop.Fault is null, $"coin-shop replay fault: {loop.Fault}");
            Check(shouldConfirm
                ? device.UpCount == wanted && device.LastPoint == confirm
                : policy.Completion.IsFaulted && device.UpCount == wanted - 1,
                $"coin-shop replay expected confirmation={shouldConfirm}, releases={device.UpCount}, last={device.LastPoint}, task error={policy.Completion.Exception}, metrics={ProtocolJson.Serialize(loop.Metrics(ocr.Metrics()))}");
            Check(device.ExpireOnce is null or { Count: 0 }, "shop replay never exercised the missed confirmation");
        }
    }

    public static async Task<object> VerifyArena(string lobby, string reward, string assets)
    {
        using var entry = Cv2.ImRead(lobby, ImreadModes.Color);
        using var panel = Cv2.ImRead(reward, ImreadModes.Color);
        Size size = new(FrameLoop.Width, FrameLoop.Height);
        Check(entry.Size() == size && panel.Size() == size, "arena replay requires 1280×720 frames");
        byte[] entryPixels = ToCapture(entry);
        await Run(ToCapture(panel), true);
        using var hidden = new Mat(panel, new Rect(518, 546, 287, 65));
        hidden.SetTo(Scalar.Black);
        await Run(ToCapture(panel), false);
        return new { verified = true, claim = new ScreenPoint(657, 579), hiddenClaim = "rejected" };

        async Task Run(byte[] rewardPixels, bool visible)
        {
            var device = new MockTouch();
            await using var ocr = new OcrQueue(assets);
            using var policy = new ArenaRewards(assets, ocr);
            using var touch = new TouchLoop(device);
            using var loop = new FrameLoop(new TwoFrameReplay(entryPixels, rewardPixels, device), policy, touch);
            int wanted = visible ? 2 : 1;
            Check(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) >= wanted, 5000),
                $"arena replay did not recognize reward, taps={string.Join(", ", device.Presses)}, fault={loop.Fault}");
            await Task.Delay(1200);
            await touch.Pause();
            Check(device.UpCount == wanted && (!visible || device.LastPoint == new ScreenPoint(657, 579)),
                $"arena reward acceptance differed from expected, visible={visible}, taps={string.Join(", ", device.Presses)}");
        }
    }

    public static async Task<object> VerifyQuiz(string before, string after, string assets,
        string? numericQuestion, string? numericFeedback, string? shortQuestion)
    {
        using var question = Cv2.ImRead(before, ImreadModes.Color);
        using var feedback = Cv2.ImRead(after, ImreadModes.Color);
        Size size = new(FrameLoop.Width, FrameLoop.Height);
        Check(question.Size() == size && feedback.Size() == size, "quiz replay requires 1280×720 frames");
        var directory = Directory.CreateTempSubdirectory("ninja3-quiz-");
        try
        {
            var progress = new DailyProgress(assets, 1, directory.FullName);
            var snapshots = new DailyProgress(assets, 2, directory.FullName);
            Check(snapshots.ReadQuizAnswers().Count == 0, "a new quiz bank must start empty");
            snapshots.SaveQuizAnswers(new() { ["before"] = new("A", []) });
            using (var beforeReplacement = snapshots.OpenQuizSnapshot())
            {
                await Task.Run(() => snapshots.SaveQuizAnswers(new() { ["after"] = new("B", []) }));
                using var previousBank = JsonDocument.Parse(beforeReplacement);
                Check(previousBank.RootElement.GetProperty("answers").GetProperty("before").GetProperty("correct").GetString() == "A" &&
                    snapshots.ReadQuizAnswers() is { Count: 1 } current && current["after"].Correct == "B",
                    "quiz reader did not retain a complete snapshot across atomic replacement");
            }
            var anotherReader = new DailyProgress(assets, 2, directory.FullName);
            using (var start = new Barrier(3))
            {
                Task ReadMany(DailyProgress store) => Task.Run(() =>
                {
                    start.SignalAndWait();
                    for (int i = 0; i < 192; i++)
                    {
                        var value = store.ReadQuizAnswers();
                        Check(value.Count == 1 && value.GetValueOrDefault("after")?.Correct is "A" or "B",
                            "an existing quiz bank appeared empty or partially replaced");
                    }
                });
                var write = Task.Run(() =>
                {
                    start.SignalAndWait();
                    for (int i = 0; i < 96; i++)
                        snapshots.SaveQuizAnswers(new() { ["after"] = new(i % 2 == 0 ? "A" : "B", []) });
                });
                await Task.WhenAll(write, ReadMany(snapshots), ReadMany(anotherReader));
            }
            await Run(question, ToCapture(feedback), expectedCount: 0);

            // The original recording answered B. Replay that same game color
            // on the row the empty bank actually picks, keeping its two peers.
            using var selected = new Mat(feedback, new Rect(1118, 352, 24, 36));
            using var gameColor = new Mat(feedback, new Rect(1118, 432, 24, 36));
            gameColor.CopyTo(selected);
            using var original = new Mat(question, new Rect(645, 425, 500, 50));
            using var oldRow = new Mat(feedback, new Rect(645, 425, 500, 50));
            original.CopyTo(oldRow);
            await Run(question, ToCapture(feedback), expectedCount: 1);
            var answer = progress.ReadQuizAnswers().Values.Single();
            Check(answer.Correct is not null || answer.Wrong.Length == 1, "feedback did not identify an answer");
            if (numericQuestion is not null && numericFeedback is not null)
            {
                using var frame = Cv2.ImRead(numericQuestion);
                using var result = Cv2.ImRead(numericFeedback);
                await Run(frame, ToCapture(result), expectedCount: 2);
                Check(progress.ReadQuizAnswers().TryGetValue("饭团自然回复的上限是多少\n15个\n20个\n30个", out var numeric)
                    && numeric.Correct == "30个" && numeric.Wrong.SequenceEqual(["15个"]),
                    "numeric options or revealed correct answer did not match the game");
            }
            if (shortQuestion is not null)
            {
                using var frame = Cv2.ImRead(shortQuestion);
                var bank = progress.ReadQuizAnswers();
                bank["武器回收商店的狗狗老板最喜欢吃什么\n饭团\n骨头\n鱼"] = new("骨头", []);
                progress.SaveQuizAnswers(bank);
                var device = new MockTouch();
                await using var ocr = new OcrQueue(assets);
                using var policy = new LandladyQuiz(assets, ocr, progress);
                using var touch = new TouchLoop(device);
                using var loop = new FrameLoop(new StepReplay([ToCapture(frame)], device), policy, touch);
                Check(device.Entered.Wait(TimeSpan.FromSeconds(8)), $"short quiz option not recognized: {loop.Fault}");
                await touch.Pause();
                Check(device.Presses.SequenceEqual([new ScreenPoint(910, 450)]), "short quiz options did not identify the known answer");
            }
            return new { verified = true, atomicSnapshot = true, concurrentReaders = 2, existingSnapshotReads = 384,
                concurrentReplacements = 96, mismatchedFeedback = "rejected", learnedCorrect = answer.Correct is not null,
                numericAnswer = numericFeedback is null ? null : "30个", singleCharacterOption = shortQuestion is null ? null : "鱼" };
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        async Task Run(Mat prompt, byte[] feedbackPixels, int expectedCount)
        {
            var progress = new DailyProgress(assets, 1, directory.FullName);
            var device = new MockTouch();
            await using var ocr = new OcrQueue(assets);
            using var policy = new LandladyQuiz(assets, ocr, progress);
            using var touch = new TouchLoop(device);
            using var loop = new FrameLoop(new TwoFrameReplay(ToCapture(prompt), feedbackPixels, device), policy, touch);
            Check(device.Entered.Wait(TimeSpan.FromSeconds(8)), $"quiz did not dispatch an answer: {loop.Fault}");
            var until = DateTime.UtcNow.AddSeconds(expectedCount > 0 ? 8 : 2);
            Dictionary<string, DailyProgress.QuizAnswer> answers;
            do
            {
                await Task.Delay(40);
                answers = progress.ReadQuizAnswers();
            } while (DateTime.UtcNow < until && (expectedCount == 0 ? answers.Count == 0 : answers.Count < expectedCount));
            await touch.Pause();
            Check(answers.Count == expectedCount && device.UpCount == 1 && device.LastPoint == new ScreenPoint(910, 370),
                $"quiz did not record feedback for exactly one selected answer, answers={answers.Count}, taps={string.Join(", ", device.Presses)}, fault={loop.Fault}");
        }
    }

    public static async Task<object> VerifyArenaCountdown(string lobby, string menu, string home, string assets)
    {
        byte[][] frames = new[] { lobby, menu, home }.Select(path =>
        {
            using var image = Cv2.ImRead(path, ImreadModes.Color);
            Check(image.Width == FrameLoop.Width && image.Height == FrameLoop.Height, $"invalid arena replay frame {path}");
            return ToCapture(image);
        }).ToArray();
        var device = new MockTouch();
        await using var ocr = new OcrQueue(assets);
        using var policy = new ArenaRewards(assets, ocr);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
        Task winner = await Task.WhenAny(policy.Completion, Task.Delay(9000));
        await touch.Pause();
        Check(winner == policy.Completion && policy.Completion.IsCompletedSuccessfully &&
            device.Presses.SequenceEqual([new ScreenPoint(60, 50), new ScreenPoint(75, 55)]),
            $"arena countdown replay expected only back navigation, taps={string.Join(", ", device.Presses)}, fault={loop.Fault}");
        return new { verified = true, countdown = "no claim", taps = device.Presses.ToArray() };
    }

    public static async Task<object> VerifyNetwork(string before, string after, string assets)
    {
        byte[][] frames = ReadFrames(before, after);
        var device = new MockTouch();
        await using var ocr = new OcrQueue(assets);
        using var passthrough = new TaskProbe(false);
        using var policy = new PresetConfirmation(ocr, passthrough);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
        await passthrough.Completion.WaitAsync(TimeSpan.FromSeconds(8));
        await touch.Pause();
        Check(device.Presses.Count == 1 && device.LastPoint.X is >= 590 and <= 690 && device.LastPoint.Y is >= 515 and <= 560,
            $"network replay expected one confirmation, presses={string.Join(", ", device.Presses)}, fault={loop.Fault}");
        return new { verified = true, device.LastPoint, device.UpCount };
    }

    public static async Task<object> VerifyBountyBattle(string ground, string rope, string boss, string assets)
    {
        using var reader = new BountyBattleReader(assets);
        using var rgba = new Mat();
        var combat = new BountyBattle();
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        var groundFrame = Read(ground);
        Check(groundFrame.Terrain == BountyTerrain.Ground, $"expected ground, read {groundFrame.Terrain}");
        combat.Update(groundFrame, touch);
        combat.Update(Read(ground), touch);
        Check(SpinWait.SpinUntil(() => device.Presses.Contains(new ScreenPoint(1090, 630)), 1000),
            $"no paired slide/jump, presses={string.Join(", ", device.Presses)}");
        var ropeFrame = Read(rope);
        Check(ropeFrame.Terrain == BountyTerrain.Rope, $"expected rope, read {ropeFrame.Terrain}");
        combat.Update(ropeFrame, touch);
        await Task.Delay(60);
        int stopped = device.DownCount;
        await Task.Delay(130);
        Check(device.DownCount == stopped, "movement continued after the rope transition");
        var bossFrame = Read(boss);
        Check(bossFrame.Terrain == BountyTerrain.Boss && bossFrame.Ninjutsu is not null, $"expected boss and skill HUD, read {bossFrame}");
        combat.Update(bossFrame, touch);
        Check(SpinWait.SpinUntil(() => device.Presses.Contains(bossFrame.Ninjutsu!.Value), 1000),
            "confirmed boss ninjutsu was not pressed");
        await Task.Delay(180);
        Check(!device.Presses.Any(p => p.X is 380 or 900), "an outer weapon was pressed without a HUD");
        await touch.Pause();
        return new { verified = true, ground = groundFrame.Terrain, rope = ropeFrame.Terrain, boss = bossFrame.Terrain,
            bossFrame.Ninjutsu, device.UpCount, device.DownCount };

        BountyBattleScreen Read(string path)
        {
            using var image = Cv2.ImRead(path, ImreadModes.Color);
            Check(image.Width == FrameLoop.Width && image.Height == FrameLoop.Height, $"invalid battle replay frame {path}");
            Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
            Check(touch.TryStamp(++seq, out FrameStamp stamp), "could not stamp battle frame");
            return reader.Read(stamp, rgba);
        }
    }

    public static async Task<object> VerifyDailyBounty(string hub, string tasks, string board, string model, string assets,
        string? expectedTaps, bool rapid)
    {
        ScreenPoint[] expected = expectedTaps is null ? [new(155, 675), new(1025, 155), new(930, 400), new(382, 307)] :
            JsonElement.Parse(expectedTaps).EnumerateArray().Select(p => new ScreenPoint(p[0].GetInt32(), p[1].GetInt32())).ToArray();
        Check(expected.Length == 4, "S bounty replay requires four expected taps");
        byte[] hubPixels = Read(hub), tasksPixels = Read(tasks), boardPixels = Read(board);
        var join = expected[^1];
        ScreenPoint refresh = new(1146, 171);
        byte[] joined = BoardNotice("bounty-daily/order-join-success", 574, 251);
        byte[][] frames = rapid
            ? [hubPixels, tasksPixels, hubPixels, boardPixels, boardPixels, boardPixels,
                BoardNotice("join-disbanded", 488, 241), boardPixels,
                BoardNotice("bounty-daily/order-join-started", 456, 241), boardPixels, joined]
            : [hubPixels, tasksPixels, hubPixels, boardPixels, joined];
        if (rapid)
            expected = [.. expected, join, join, refresh, join, refresh, join];
        using var rank = await RankModel.Open(model, useGpu: true, requireGpu: true, batchSize: 6);
        await using var ocr = new OcrQueue(assets);
        using var policy = new DailyBounty(assets, ocr, 'S', rank, activeInvite: false, passiveInvite: false, joinInterval: 60);
        ReplayStep[] steps = [.. expected.Select((point, index) => new ReplayStep($"S bounty step {index + 1}",
            point.X, point.Y, Tolerance: 0)), new ReplayStep("successful join notice")];
        var device = new ReplayDevice(steps, frames);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(device, policy, touch);
        var until = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < until && device.Index < expected.Length && !policy.Completion.IsCompleted &&
            loop.Fault is null && touch.Fault is null)
            await Task.Delay(25);
        await Task.Delay(300); // The success notice must not produce any further joins or refreshes.
        await touch.Pause();
        Check(device.Index == expected.Length && loop.Fault is null && touch.Fault is null,
            $"S bounty replay stopped at step {device.Index + 1}: frame={loop.Fault}, touch={touch.Fault}, flow={policy.Completion.Exception}");
        return new { verified = true, taps = expected, rank.Backend };

        byte[] BoardNotice(string template, int x, int y)
        {
            using var image = Cv2.ImRead(board, ImreadModes.Color);
            using var notice = Cv2.ImRead(Path.Combine(assets, template + ".png"), ImreadModes.Color);
            using var destination = new Mat(image, new Rect(x, y, notice.Width, notice.Height));
            notice.CopyTo(destination);
            return ToCapture(image);
        }

        static byte[] Read(string path)
        {
            using var image = Cv2.ImRead(path, ImreadModes.Color);
            Check(image.Width == FrameLoop.Width && image.Height == FrameLoop.Height, $"invalid bounty replay frame {path}");
            return ToCapture(image);
        }
    }

    public static async Task<object> VerifyOwnedBounty(string board, string ownedList, string assets)
    {
        byte[][] frames = ReadFrames(board, ownedList, ownedList);
        await using var ocr = new OcrQueue(assets);
        using var policy = new DailyBounty(assets, ocr, 'S', null, false, false, ownedOrdersOnly: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
        var until = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < until && device.UpCount < 2 && loop.Fault is null && !policy.Completion.IsCompleted)
            await Task.Delay(25);
        await Task.Delay(1300);
        await touch.Pause();
        var taps = device.Presses.ToArray();
        Check(taps.Length == 2 && taps[0] == BountyOwnedOrderPage.Toggle &&
            taps[1].X is >= 110 and <= 365 && taps[1].Y is >= 235 and <= 430 &&
            policy.Scene == GameScene.BountyOwnedOrders && loop.Fault is null,
            $"owned bounty must open the inventory, select its first S card and await a create button, " +
            $"taps={string.Join(", ", taps)}, scene={policy.Scene}, fault={loop.Fault}, flow={policy.Completion.Exception}");
        return new { verified = true, taps };
    }

    public static async Task<object> VerifyIntelligence(string before, string assets, int expectedShop)
    {
        Check(expectedShop is >= 0 and < 5, "expected shop must be in 0..4");
        using var image = Cv2.ImRead(before, ImreadModes.Color);
        Check(image.Width == FrameLoop.Width && image.Height == FrameLoop.Height, "invalid intelligence replay frame");
        byte[] frame = ToCapture(image);
        Rect slot = IntelligencePortraits.Slots[9 + expectedShop];
        var expected = new ScreenPoint(slot.X + slot.Width / 2, slot.Y + slot.Height / 2);
        using var portraits = await IntelligencePortraits.Open(assets, offlineCpu: false);
        await using var ocr = new OcrQueue(assets);
        using var policy = new IntelligenceActivity(assets, ocr, portraits, continuous: false);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay([frame], device), policy, touch);
        var until = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < until && device.UpCount == 0 && !policy.Completion.IsCompleted && loop.Fault is null)
            await Task.Delay(20);
        await touch.Pause();
        Check(device.Presses.SequenceEqual([expected]),
            $"intelligence placement expected {expected}, taps={string.Join(", ", device.Presses)}, fault={loop.Fault}, metrics={ProtocolJson.Serialize(loop.Metrics())}");
        return new { verified = true, selected = expected, portraits.Backend };
    }

    public static async Task<object> VerifyAbyss(string other, string preparation, string rewards, string relay, string assets)
    {
        byte[] first = Read(other), list = Read(preparation), panel = Read(rewards), revive = Read(relay);
        var device = new MockTouch();
        await using var ocr = new OcrQueue(assets);
        using var policy = new AbyssPreparation(assets, ocr);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay([first, list, panel, list, revive], device), policy, touch);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && device.UpCount < 5 && loop.Fault is null && !policy.Completion.IsCompleted)
            await Task.Delay(20);
        await touch.Pause();
        ScreenPoint[] expected = [new(290, 605), new(494, 441), new(984, 201), new(1067, 444), new(445, 350)];
        Check(device.Presses.SequenceEqual(expected), $"abyss preparation sequence, taps={string.Join(", ", device.Presses)}, fault={loop.Fault}");
        return new { verified = true, taps = device.Presses.ToArray() };

        static byte[] Read(string path)
        {
            using var image = Cv2.ImRead(path, ImreadModes.Color);
            Check(image.Width == FrameLoop.Width && image.Height == FrameLoop.Height, $"invalid Abyss replay frame {path}");
            return ToCapture(image);
        }
    }

    public static async Task<object> VerifyXumi(string tasks, string lobby, string setup, string assets)
    {
        byte[][] frames = ReadFrames(tasks, lobby, setup);
        var device = new MockTouch();
        await using var ocr = new OcrQueue(assets);
        using var policy = new XumiTrials(assets, ocr);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
        var until = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < until && device.UpCount < 3 && loop.Fault is null && !policy.Completion.IsCompleted)
            await Task.Delay(20);
        await touch.Pause();
        Check(device.Presses.Count == 3 && device.Presses.ElementAt(1) == new ScreenPoint(330, 355) &&
            device.LastPoint.X is >= 1050 and <= 1150 && device.LastPoint.Y is >= 600 and <= 665,
            $"xumi daily route, taps={string.Join(", ", device.Presses)}, fault={loop.Fault}");
        return new { verified = true, taps = device.Presses.ToArray() };
    }

    public static async Task<object> VerifyWeekend(string summary, string tasks, string assets, string modelPath)
    {
        byte[][] frames = ReadFrames(summary, tasks);
        var device = new MockTouch();
        using var model = await WeekendModel.Open(modelPath, offlineCpu: false);
        await using var ocr = new OcrQueue(assets);
        using var policy = new WeekendRace(assets, ocr, model, "multiplayer", "daily");
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay(frames, device), policy, touch);
        var until = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < until && device.UpCount < 2 && loop.Fault is null && !policy.Completion.IsCompleted)
            await Task.Delay(20);
        await touch.Pause();
        Check(device.Presses.SequenceEqual([new ScreenPoint(640, 667), new ScreenPoint(1160, 105)]),
            $"weekend replay expected returning and unclaimed tasks, taps={string.Join(", ", device.Presses)}, fault={loop.Fault}");
        return new { verified = true, taps = device.Presses.ToArray(), model.Backend };
    }

    private static byte[][] ReadFrames(params string[] paths) =>
        paths.Select(path =>
        {
            using var image = Cv2.ImRead(path, ImreadModes.Color);
            Check(image.Width == FrameLoop.Width && image.Height == FrameLoop.Height, $"invalid replay frame {path}");
            return ToCapture(image);
        }).ToArray();

    internal static byte[] ToCapture(Mat image)
    {
        using var rgba = new Mat();
        Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
        Cv2.Flip(rgba, rgba, FlipMode.X);
        byte[] pixels = new byte[FrameLoop.BufferSize];
        System.Runtime.InteropServices.Marshal.Copy(rgba.Data, pixels, 0, pixels.Length);
        return pixels;
    }

    private static async Task RetryActivities(bool failBountyStatus = false)
    {
        List<string> events = [];
        int attempted = 0;
        using var queue = new DailySequence(events.Add, retryDelay: 0);
        queue.Add("first", () =>
        {
            bool firstAttempt = ++attempted == 1;
            var check = firstAttempt && failBountyStatus ? new FaultingBountyProbe() : new TaskProbe(firstAttempt);
            return new(check, check, check.Completion, () => events.Add("first"));
        }, recheckAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        queue.Add("second", () =>
        {
            var check = new TaskProbe(false);
            return new(check, check, check.Completion, () => events.Add("second"));
        });
        queue.Add("third", () =>
        {
            var check = new TaskProbe(false);
            return new(check, check, check.Completion, () => events.Add("third"));
        });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay([new byte[FrameLoop.BufferSize]], device), queue, touch);
        await queue.Completion.WaitAsync(TimeSpan.FromSeconds(4));
        string cause = failBountyStatus ? "simulated bounty status failure" : "simulated task timeout";
        Check(loop.Fault is null && events.SequenceEqual(["正在检查first。", $"first · {cause} · 保留进度，稍后重试",
            "正在检查second。", "second", "正在检查third。", "third", "正在检查first。", "first"]),
            "failure did not announce the remaining daily and then a retry");
    }

    private static async Task RecoverCapture()
    {
        var source = new InterruptCapture();
        var device = new MockTouch();
        using var policy = new SimulatedFrames(0);
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(source, policy, touch);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && !source.Continued)
            await Task.Delay(15);
        await touch.Pause();
        var metrics = ProtocolJson.ToElement(loop.Metrics());
        Check(source.Continued && metrics.GetProperty("captureFailures").GetInt64() == 3 && loop.Fault is null,
            "temporary capture failures failed to recover");
    }

    private static async Task RecheckActivities()
    {
        var start = new DateTimeOffset(2026, 11, 23, 20, 50, 0, TimeSpan.Zero);
        long elapsed = 0;
        int dailyRuns = 0, houseRuns = 0;
        using var queue = new DailySequence(_ => { }, clock: () => start.AddMinutes(Interlocked.Read(ref elapsed)));
        queue.Add("daily", () =>
        {
            var check = new TaskProbe(false);
            return new(check, check, check.Completion, () => Interlocked.Increment(ref dailyRuns));
        });
        queue.Add("house", () =>
        {
            var check = new TaskProbe(false);
            return new(check, check, check.Completion, () => Interlocked.Increment(ref houseRuns));
        }, recheckAt: start.AddMinutes(20));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay([new byte[FrameLoop.BufferSize]], device), queue, touch);
        await Until(() => Volatile.Read(ref dailyRuns) == 1);
        Check(houseRuns == 0 && !queue.Completion.IsCompleted, "cached house deadline did not keep the plan pending");
        Interlocked.Exchange(ref elapsed, 15);
        await Until(() => Volatile.Read(ref dailyRuns) == 2);
        Check(houseRuns == 0, "daily rollover ran the house before its deadline");
        Interlocked.Exchange(ref elapsed, 20);
        await queue.Completion.WaitAsync(TimeSpan.FromSeconds(4));
        Check(houseRuns == 1 && dailyRuns == 2, "house deadline did not recheck exactly once");

        static async Task Until(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (!condition() && DateTime.UtcNow < deadline)
                await Task.Delay(15);
            Check(condition(), "daily schedule did not advance");
        }
    }

    private static async Task StayOnlineAcrossReset()
    {
        var reset = new DateTimeOffset(2026, 11, 24, 5, 0, 0, TimeSpan.FromHours(8));
        long milliseconds = -1;
        int started = 0, deferred = 0, waits = 0, resets = 0;
        using var queue = new DailySequence(message =>
        {
            if (message.StartsWith("今日任务已处理")) Interlocked.Increment(ref waits);
            if (message.StartsWith("已到北京时间")) Interlocked.Increment(ref resets);
        }, clock: () => reset.AddMilliseconds(Interlocked.Read(ref milliseconds)), stayOnline: true);
        queue.Add("done", () => { Interlocked.Increment(ref started); return null; });
        queue.Add("deferred", () =>
        {
            Interlocked.Increment(ref deferred);
            var probe = new TaskProbe(false);
            return new(probe, probe, Task.FromException(new ActivityDeferredTodayException("今日已收取")), () => { });
        });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay([new byte[FrameLoop.BufferSize]], device), queue, touch);
        for (int expected = 1; expected <= 2; expected++)
        {
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (Volatile.Read(ref waits) < expected && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Check(waits == expected && started == expected && deferred == expected && resets == expected - 1 &&
                !queue.Completion.IsCompleted && loop.Fault is null, "online plan failed to rearm once at 05:00");
            Interlocked.Exchange(ref milliseconds, expected - 1);
        }
        await Task.Delay(80);
        Check(waits == 2 && started == 2 && deferred == 2 && device.DownCount == 0, "idle frames repeated daily work");
    }

    private static async Task YieldBetweenActivities(bool deadlinesDue = false, bool background = false)
    {
        List<string> events = [];
        var start = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.FromHours(8));
        int minutes = 0;
        using var queue = new DailySequence(_ => { }, clock: () => start.AddMinutes(minutes));
        queue.Add("activity", () =>
        {
            var activity = new CheckpointProbe(events, deadlinesDue ? () => minutes++ : null);
            return new(activity, activity, activity.Completion, () => events.Add("finish"));
        }, background: background);
        queue.Add("daily", () =>
        {
            var check = new TaskProbe(false);
            return new(check, check, check.Completion, () => events.Add("daily"));
        }, afterOtherTasks: background);
        if (deadlinesDue)
        {
            foreach (string label in new[] { "house", "patrol" })
            {
                queue.Add(label, () =>
                {
                    var check = new TaskProbe(false, canReceiveBountyInvite: true);
                    return new(check, check, check.Completion, () => events.Add(label));
                }, recheckAt: start.AddMinutes(1));
            }
        }
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var loop = new FrameLoop(new StepReplay([new byte[FrameLoop.BufferSize]], device), queue, touch);
        await queue.Completion.WaitAsync(TimeSpan.FromSeconds(4));
        string[] expected = background ? ["daily", "start", "finish battle", "leave", "home", "house", "patrol", "resume", "finish"] :
            deadlinesDue ? ["start", "finish battle", "leave", "home", "house", "patrol", "resume", "finish", "daily"] :
            ["leave", "home", "daily", "resume", "finish"];
        Check(events.SequenceEqual(expected), $"unexpected checkpoint sequence: {string.Join(", ", events)}");
    }

    private sealed class CheckpointProbe(List<string> events, Action? crossDeadline) : IActivityCheckpoint, IFramePolicy, IDisposable
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool leaving;
        private bool resumed;
        private int step;
        public bool CanYield => !leaving && !resumed && step != 1;
        public bool IsExtra => crossDeadline is null;
        public bool Parked { get; private set; }
        public Task Completion => completion.Task;
        public void ReturnToHome()
        {
            leaving = true;
            events.Add("leave");
        }
        public void Resume()
        {
            Parked = false;
            resumed = true;
            events.Add("resume");
        }
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch)
        {
            if (resumed)
                completion.TrySetResult();
            else if (leaving && !Parked)
            {
                Parked = true;
                events.Add("home");
            }
            else if (!leaving && crossDeadline is not null)
            {
                if (step++ == 0)
                {
                    events.Add("start");
                    crossDeadline();
                }
                else events.Add("finish battle");
            }
        }
        public void Dispose() { }
    }

    private sealed class InterruptCapture : IFrameSource
    {
        private int captured;
        public bool Continued => Volatile.Read(ref captured) > 8;
        public void Capture(Span<byte> pixels)
        {
            int current = Interlocked.Increment(ref captured);
            if (current is >= 3 and <= 5)
                throw new FrameCaptureUnavailableException("simulated SDK interruption");
            pixels[0] = 1;
        }
    }

    private sealed class FaultingBountyProbe() : TaskProbe(false), IBountyActivity
    {
        public bool HasExpandedInvitation => throw new InvalidOperationException("simulated bounty status failure");
        public bool FinishedInvitedRound => throw new InvalidOperationException("queried a failed bounty");
        public bool WaitingForInvitation => false;
        public bool MayRecruitWhenIdle => false;
        public bool RewardQuotaExhausted => false;
        public string CompletionMessage => "";
        public bool CanYield => false;
        public bool Parked => false;
        public bool IsExtra => false;
        public void RecheckTeamRewards() { }
        public void ReturnToHome() { }
        public void Resume() { }
    }

    private class TaskProbe(bool fail, bool canReceiveBountyInvite = false) : IFramePolicy, IDisposable
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => completion.Task;
        public bool CanReceiveBountyInvite => canReceiveBountyInvite;
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch)
        {
            if (fail)
                completion.TrySetException(new TimeoutException("simulated task timeout"));
            else
                completion.TrySetResult();
        }
        public void Dispose() { }
    }

    private sealed class TwoFrameReplay(byte[] before, byte[] after, MockTouch touch) : IFrameSource
    {
        public void Capture(Span<byte> pixels) =>
            (Volatile.Read(ref touch.UpCount) == 0 ? before : after).AsSpan().CopyTo(pixels);
    }

    private sealed class StepReplay(byte[][] frames, MockTouch touch) : IFrameSource
    {
        public void Capture(Span<byte> pixels) =>
            frames[Math.Min(Volatile.Read(ref touch.UpCount), frames.Length - 1)].AsSpan().CopyTo(pixels);
    }

    private static async Task SlowSdk()
    {
        using var block = new ManualResetEventSlim(false);
        var device = new MockTouch { Block = block };
        using var touch = new TouchLoop(device);
        try
        {
            Check(touch.TryStamp(1, out var first) && touch.Submit(Tap(first, 3, 0, 180, 199)),
                "first tap was rejected");
            Check(device.Entered.Wait(3000), "first tap did not reach SDK");
            Check(touch.TryStamp(2, out var old) && touch.Submit(Tap(old, 4, 0, 25, 120)),
                "waiting tap was rejected");
            await Task.Delay(90);
            block.Set();
            await Task.Delay(30);
            Check(device.DownCount == 1, "expired tap reached SDK");
            var metrics = ProtocolJson.ToElement(touch.Metrics());
            Check(metrics.GetProperty("expired").GetInt64() == 1, "deadline miss was not recorded");

            block.Reset();
            device.Entered.Reset();
            Check(touch.TryStamp(3, out var next) && touch.Submit(Tap(next, 5, 0, 190, 900)),
                "second live tap was rejected");
            Check(device.Entered.Wait(3000), "second live tap did not reach SDK");
            Check(touch.TryStamp(4, out var queued) && touch.Submit(Tap(queued, 4, 30, 120, 180)),
                "tap before pause was rejected");
            Task pause = touch.Pause();
            Check(!pause.IsCompleted && !touch.Resume(), "pause acknowledged while SDK was busy");
            block.Set();
            await pause.WaitAsync(TimeSpan.FromSeconds(3));
            Check(device.UpCount == 2, "pause acknowledged before contact release");
            Check(touch.Resume(), "resume rejected after confirmed release");
            Check(!touch.Submit(Tap(queued, 4, 0, 190, 199)), "old generation accepted after resume");
            await Task.Delay(200);
            Check(device.DownCount == 2, "tap from before pause was replayed");
            Check(touch.TryStamp(5, out var newFrame) && !touch.Submit(Tap(newFrame, 5, 0, 900, 1001)),
                "finger 5 exceeded its one-second horizon");
            FrameStamp stale = newFrame with { CapturedAt = newFrame.CapturedAt - Qpc.Milliseconds(201) };
            Check(!touch.Submit(Tap(stale, 5, 500, 50, 600)),
                "finger 5 incorrectly used its action horizon as frame admission window");
        }
        finally
        {
            block.Set();
        }
    }

    private static async Task SceneChange()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        Check(touch.TryStamp(1, out var old) && touch.Submit(Tap(old, 5, 0, 150, 900)),
            "scene setup tap was rejected");
        Check(device.Entered.Wait(3000), "scene setup tap did not reach SDK");
        Check(touch.TryStamp(2, out var scene) && touch.ChangeScene(scene), "scene change was rejected");
        Check(!touch.Submit(Tap(scene, 5, 0, 180, 199)), "scene change accepted an old frame");
        Check(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 1, 3000),
            "scene change did not release contact");
        await touch.Pause().WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task ExpiryAtSdkBoundary()
    {
        var device = new MockTouch { BeforeDispatchMs = 125 };
        using var touch = new TouchLoop(device);
        Check(touch.TryStamp(1, out var stamp) && touch.Submit(Tap(stamp, 3, 0, 80, 190)),
            "boundary test tap was rejected");
        await Task.Delay(200);
        await touch.Pause().WaitAsync(TimeSpan.FromSeconds(3));
        Check(device.DownCount == 0 && device.UpCount == 0, "expired tap reached SDK");
        var metrics = ProtocolJson.ToElement(touch.Metrics());
        Check(metrics.GetProperty("expired").GetInt64() == 1, "SDK boundary miss was not recorded");
    }

    private static async Task ContinuousMovement()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        Check(touch.TryStamp(1, out var first), "movement could not obtain a frame stamp");
        long firstDeadline = first.CapturedAt + Qpc.Milliseconds(3000);
        var initial = new TouchPlan(first, Qpc.Now, firstDeadline, 1, true,
        [
            new(100, 100, first.CapturedAt, first.CapturedAt + Qpc.Milliseconds(180), firstDeadline, true),
            new(180, 100, first.CapturedAt + Qpc.Milliseconds(800),
                first.CapturedAt + Qpc.Milliseconds(880), firstDeadline, false)
        ]);
        Check(!touch.Submit(initial with { ExpiresAt = firstDeadline + 1 }), "movement exceeded three seconds");
        Check(touch.Submit(initial), "movement plan was rejected");
        Check(device.Entered.Wait(3000), "movement did not reach SDK");
        Check(touch.TryStamp(2, out var replacement), "replacement could not obtain a frame stamp");
        long replacementDeadline = replacement.CapturedAt + Qpc.Milliseconds(500);
        var continued = new TouchPlan(replacement, Qpc.Now, replacementDeadline, 1, true,
        [
            new(120, 100, replacement.CapturedAt + Qpc.Milliseconds(25),
                replacement.CapturedAt + Qpc.Milliseconds(190), replacementDeadline, false)
        ]);
        Check(touch.Submit(continued), "movement replacement was rejected");
        Check(SpinWait.SpinUntil(() => Volatile.Read(ref device.DownCount) >= 2, 3000),
            "scheduled replacement did not reach SDK");
        Check(device.UpCount == 0, "continuous replacement lifted the contact");
        Check(touch.TryStamp(3, out var cancel) && touch.Revoke(cancel, 1), "movement could not be revoked");
        Check(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 1, 3000),
            "movement revocation did not release contact");
        Check(!touch.Submit(continued), "cancellation allowed an older plan to come back");
        await Task.Delay(950);
        Check(device.DownCount == 2, "an action from the replaced movement was replayed");
        var metrics = ProtocolJson.ToElement(touch.Metrics());
        Check(metrics.GetProperty("scheduledLateness").GetProperty("count").GetInt64() == 1,
            "scheduled and immediate latency were not counted separately");
    }

    private static async Task ReleaseFailure()
    {
        var device = new MockTouch { FailRelease = true };
        var touch = new TouchLoop(device);
        try
        {
            Check(touch.TryStamp(1, out var stamp) && touch.Submit(Tap(stamp, 5, 0, 160, 900)),
                "release test setup rejected");
            Check(device.Entered.Wait(3000), "release test tap did not reach SDK");
            try
            {
                await touch.Pause().WaitAsync(TimeSpan.FromSeconds(3));
                throw new InvalidOperationException("pause succeeded despite failed SDK release");
            }
            catch (AggregateException)
            {
                Check(!touch.Resume(), "resume succeeded despite failed release");
            }
        }
        finally
        {
            try
            {
                touch.Dispose();
            }
            catch (AggregateException)
            {
                // The same SDK failure must propagate through shutdown.
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
