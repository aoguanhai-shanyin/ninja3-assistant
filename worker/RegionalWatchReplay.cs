using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class RegionalWatchReplay
{
    private static readonly Rect JoinButton = new(390, 545, 200, 65);

    public static async Task<object> Verify(string root, string assets)
    {
        const string positiveFile = "tests/fixtures/experiments/2026-11-27/regional-boss/user-card-full.png";
        const string expiredFile = "tests/fixtures/experiments/2026-11-27/regional-boss/current-screen.png";
        const string textFile = "tests/fixtures/experiments/2026-11-27/regional-boss-listening/live-region-listening.png";
        const string familyFile = "tests/fixtures/experiments/2026-11-27/regional-boss-listening/current.png";
        using var positive = Read(positiveFile);
        using var expired = Read(expiredFile);
        using var text = Read(textFile);
        using var family = Read(familyFile);
        using var watch = new RegionalWatch(assets);
        var hit = watch.Find(positive);
        Check(hit is { } point && Contains(JoinButton, point), "The real regional recruitment card was not located.");
        Check(watch.Find(expired) is null, "The expired card produced a join.");
        Check(watch.Find(text) is null, "Real text-only regional chat produced a join.");
        Check(!RegionalWatch.RegionSelected(family) && watch.Find(family) is null,
            "The family video card produced a regional join.");

        Vec4b background = positive.At<Vec4b>(100, 3);
        Scalar cream = new(background.Item0, background.Item1, background.Item2, background.Item3);
        using var empty = positive.Clone();
        Cv2.Rectangle(empty, new Rect(0, 70, 733, 575), cream, -1);
        Check(RegionalWatch.RegionSelected(empty) && watch.Find(empty) is null,
            "The derived empty regional chat acquired a join or lost its selected tab.");
        using var shifted = positive.Clone();
        Rect card = new(80, 405, 535, 210);
        Cv2.Rectangle(shifted, card, cream, -1);
        using (var originalCard = new Mat(positive, card))
        using (var movedCard = new Mat(shifted, new Rect(card.X, card.Y - 100, card.Width, card.Height)))
            originalCard.CopyTo(movedCard);
        var shiftedHit = watch.Find(shifted);
        Check(hit is { } first && shiftedHit is { } moved && Math.Abs(first.X - moved.X) <= 3 &&
            Math.Abs(first.Y - 100 - moved.Y) <= 3,
            $"The shifted card did not retain its actual vertical position: {hit} -> {shiftedHit}.");
        using var withoutTitle = positive.Clone();
        var goldLow = new Scalar(201, 141, 0, 0);
        var goldHigh = new Scalar(255, 255, 144, 255);
        using (var title = new Mat(withoutTitle, new Rect(260, 414, 140, 39)))
        using (var nonGold = new Mat())
        {
            Cv2.InRange(title, goldLow, goldHigh, nonGold);
            Cv2.BitwiseNot(nonGold, nonGold);
            title.SetTo(cream, nonGold);
        }
        using (var originalMask = new Mat())
        using (var titleRemovedMask = new Mat())
        {
            Cv2.InRange(positive, goldLow, goldHigh, originalMask);
            Cv2.InRange(withoutTitle, goldLow, goldHigh, titleRemovedMask);
            Check(Cv2.Norm(originalMask, titleRemovedMask, NormTypes.L1) == 0,
                "The non-boss negative must preserve the gold geometry as well as the join button.");
        }
        using (var originalJoin = new Mat(positive, JoinButton))
        using (var retainedJoin = new Mat(withoutTitle, JoinButton))
            Check(Cv2.Norm(originalJoin, retainedJoin, NormTypes.L1) == 0,
                "The non-boss negative must retain the real join button.");
        Check(watch.Find(withoutTitle) is null, "A join button without the boss-stage title produced a join.");

        CheckBottomUp(positive, hit, "original card");
        using (var unchangedMessages = positive.Clone())
        {
            var pixel = unchangedMessages.At<Vec4b>(400, 900);
            unchangedMessages.Set(400, 900, new Vec4b((byte)(255 - pixel.Item0), pixel.Item1, pixel.Item2, pixel.Item3));
            CheckBottomUp(unchangedMessages, hit, "unrelated change outside messages");
            var border = unchangedMessages.At<Vec4b>(640, 732);
            byte sameGoldRed = border.Item0 is 201 or 0 ? (byte)(border.Item0 + 1) : (byte)(border.Item0 - 1);
            unchangedMessages.Set(640, 732, new Vec4b(sameGoldRed, border.Item1, border.Item2, border.Item3));
            CheckBottomUp(unchangedMessages, hit, "unrelated change inside messages with unchanged gold geometry");
            foreach (int x in (ReadOnlySpan<int>)[600, 640, 700])
                unchangedMessages.Set(55, x, new Vec4b(62, 89, 139, 255));
            Check(!RegionalWatch.RegionSelected(unchangedMessages), "The wrong-tab fixture still selects the region.");
            CheckBottomUp(unchangedMessages, null, "wrong tab with the same cached card");
        }
        CheckBottomUp(positive, hit, "return to the regional tab");
        CheckBottomUp(withoutTitle, null, "same join button with its boss title removed");
        CheckBottomUp(shifted, shiftedHit, "moved card");
        CheckBottomUp(expired, null, "expired card");
        CheckBottomUp(text, null, "text-only chat");
        CheckBottomUp(family, null, "family tab");

        using var transition = positive.Clone();
        transition.Set(523, 401, new Vec4b(10, 100, 220, 255));
        transition.Set(523, 747, new Vec4b(230, 150, 10, 255));
        byte[] transitionPixels = Capture(transition);
        Check(RegionalBossChat.Visible(transition, rgba: true) &&
            PresetConfirmation.TeamInviteButtonsVisible(transitionPixels),
            "The derived transition must retain chat and trigger the invitation pixel guard.");
        using (var reader = new GameScreenReader(assets, systemControlsOnly: true))
            Check(reader.DeclineTeamInvitation(transition) is null,
                "The derived transition unexpectedly contains a real decline control.");

        string derived = Path.Combine(root, "data/experiments/2026-11-27/regional-watch-low-latency/fixtures");
        Directory.CreateDirectory(derived);
        Save(empty, "empty-regional-chat.png");
        Save(shifted, "card-up-100.png");
        Save(withoutTitle, "join-without-boss-title.png");
        Save(transition, "invitation-pixels-without-invite.png");
        byte[] emptyPixels = Capture(empty), positivePixels = Capture(positive), shiftedPixels = Capture(shifted);
        var directory = Directory.CreateTempSubdirectory("ninja3-regional-watch-");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1000);
        try
        {
            object transitionProof = await RejectTransition();
            object originalTiming = await SingleFrame(positivePixels, JoinButton, 1);
            object shiftedTiming = await SingleFrame(shiftedPixels,
                new Rect(JoinButton.X, JoinButton.Y - 100, JoinButton.Width, JoinButton.Height), 2);
            object sameMaskTiming = await SingleFrame(positivePixels, JoinButton, 4, Capture(withoutTitle));
            var metrics = ProtocolJson.ToElement(ocr.Metrics());
            Check(metrics.GetProperty("recognition").GetProperty("count").GetInt64() == 0 &&
                metrics.GetProperty("wait").GetProperty("count").GetInt64() == 0,
                "The regional watch submitted OCR work.");
            return new { verified = true, gameInput = "timestamped mock only", singleCardFrames = 1,
                maximumFeedToDownMs = 200, transitionProof, originalTiming, shiftedTiming, sameMaskTiming, ocr = metrics,
                recognition = new { positive = hit, shifted = shiftedHit, expiredRejected = true,
                    textOnlyRejected = true, familyVideoRejected = true, missingBossTitleRejected = true, bottomUpParity = true },
                sources = new { positiveFile, expiredFile, textFile, familyFile },
                derivedFixtures = new { directory = derived, synthetic = true,
                    scope = "The real card was moved up 100 pixels; its original position was erased. " +
                        "The non-boss negative erases only the title and retains the original join button." } };
        }
        finally { directory.Delete(recursive: true); }

        void CheckBottomUp(Mat frame, ScreenPoint? expected, string label)
        {
            using var bottomUp = new Mat();
            Cv2.Flip(frame, bottomUp, FlipMode.X);
            Check(RegionalBossChat.Visible(bottomUp, rgba: true, bottomUp: true) == RegionalBossChat.Visible(frame, rgba: true) &&
                RegionalWatch.RegionSelected(bottomUp, bottomUp: true) == RegionalWatch.RegionSelected(frame),
                $"Bottom-up visibility or selected-tab parity failed: {label}.");
            Check(watch.Find(bottomUp, bottomUp: true) == expected && watch.Find(bottomUp, bottomUp: true) == expected &&
                watch.Find(frame) == expected, $"Bottom-up recruitment parity on repeated frames failed: {label}.");
        }

        async Task<object> RejectTransition()
        {
            var progress = new DailyProgress(directory.FullName, 3, directory.FullName);
            var device = new TimedTouch();
            using var touch = new TouchLoop(device);
            using var policy = new RegionalBoss(assets, ocr, progress);
            await touch.Initialized;
            long sequence = 0;
            for (int index = 0; index < 8; index++)
            {
                Check(touch.TryStamp(++sequence, out var frame), "Mock watch refused a transition warmup frame.");
                policy.Recognize(frame, emptyPixels);
                if (touch.IsCurrent(frame)) policy.Decide(frame, touch);
                await Task.Delay(5);
            }
            Check(device.Presses.IsEmpty && !policy.Completion.IsCompleted, "Transition warmup was not idle.");
            Check(touch.TryStamp(++sequence, out var candidate), "Mock watch refused the old candidate frame.");
            policy.Recognize(candidate, positivePixels); // Leave its match pending without a decision.
            Check(touch.TryStamp(++sequence, out var current), "Mock watch refused the guarded transition frame.");
            policy.Recognize(current, transitionPixels);
            if (touch.IsCurrent(current)) policy.Decide(current, touch);
            await Task.Delay(200);
            Check(touch.Fault is null && device.Presses.IsEmpty && !policy.Completion.IsCompleted,
                "An invitation-guarded transition reused the preceding frame's recruitment point.");
            return new { staleCandidateRejected = true, invitationPixels = true, realDeclineControl = false,
                presses = device.Presses.Count, normalFirstFrameJoinVerifiedBySeparateFreshInstances = true };
        }

        async Task<object> SingleFrame(byte[] pixels, Rect expected, int index, byte[]? warmupPixels = null)
        {
            var progress = new DailyProgress(directory.FullName, index, directory.FullName);
            var device = new TimedTouch();
            using var touch = new TouchLoop(device);
            using var policy = new RegionalBoss(assets, ocr, progress);
            await touch.Initialized;
            long sequence = 0;
            var warmup = Stopwatch.StartNew();
            do
            {
                Check(touch.TryStamp(++sequence, out var frame), "Mock watch refused a warmup frame.");
                policy.Recognize(frame, warmupPixels ?? emptyPixels);
                if (touch.IsCurrent(frame)) policy.Decide(frame, touch);
                Check(touch.Fault is null && device.Presses.IsEmpty && !policy.Completion.IsCompleted,
                    "The empty-channel warmup clicked, faulted or completed.");
                await Task.Delay(10);
            } while (warmup.ElapsedMilliseconds < 1200);
            var before = ProtocolJson.ToElement(ocr.Metrics());
            Check(before.GetProperty("recognition").GetProperty("count").GetInt64() == 0 &&
                before.GetProperty("wait").GetProperty("count").GetInt64() == 0,
                "Empty-channel warmup submitted OCR work.");

            long feed = Qpc.Now;
            Check(touch.TryStamp(++sequence, out var cardFrame), "Mock watch refused the new card frame.");
            long recognize = Qpc.Now;
            policy.Recognize(cardFrame, pixels);
            long recognized = Qpc.Now;
            Check(touch.IsCurrent(cardFrame), "The new card frame was invalidated before its decision.");
            policy.Decide(cardFrame, touch);
            long decided = Qpc.Now;
            // Do not feed another policy frame: the first card frame must submit the join itself.
            Press down = await device.FirstDown.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
            Check(Milliseconds(feed, down.At) <= 200 && Contains(expected, down.Point),
                $"The first new card frame missed its 200ms join target: {Milliseconds(feed, down.At):F3}ms at {down.Point}.");
            await Task.Delay(1100);
            Check(touch.Fault is null && device.Presses.Count == 1 && !policy.Completion.IsCompleted &&
                progress.ReadRegionalBossWins(DailyProgress.GameDay(DateTimeOffset.UtcNow)) == 0,
                "The single new-card frame faulted, repeated input, completed or counted a success.");
            var after = ProtocolJson.ToElement(ocr.Metrics());
            Check(after.GetProperty("recognition").GetProperty("count").GetInt64() == 0 &&
                after.GetProperty("wait").GetProperty("count").GetInt64() == 0,
                "The first-card join relied on or submitted delayed OCR.");
            return new { expected, down = down.Point, cardFramesFed = 1,
                stampMs = Milliseconds(feed, recognize), recognizeMs = Milliseconds(recognize, recognized),
                decideMs = Milliseconds(recognized, decided), decideStartToDownMs = Milliseconds(recognized, down.At),
                postDecideWaitMs = Math.Max(0, Milliseconds(decided, down.At)),
                downDuringDecide = down.At < decided, feedToDownMs = Milliseconds(feed, down.At), ocr = after };
        }
        Mat Read(string relative)
        {
            using var bgr = Cv2.ImRead(Path.Combine(root, relative), ImreadModes.Color);
            if (bgr.Empty() || bgr.Size() != new Size(1280, 720))
                throw new InvalidDataException($"Regional watch needs its archived 1280×720 fixture: {relative}");
            return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        }
        void Save(Mat rgba, string name)
        {
            using var bgr = rgba.CvtColor(ColorConversionCodes.RGBA2BGR);
            Cv2.ImWrite(Path.Combine(derived, name), bgr);
        }
    }

    private readonly record struct Press(ScreenPoint Point, long At);

    private sealed class TimedTouch : ITouchDevice
    {
        public readonly ConcurrentQueue<Press> Presses = new();
        public readonly TaskCompletionSource<Press> FirstDown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool TryDown(int finger, int x, int y, long deadline, out long started)
        {
            started = Qpc.Now;
            if (started > deadline) return false;
            var press = new Press(new(x, y), started);
            Presses.Enqueue(press);
            FirstDown.TrySetResult(press);
            return true;
        }
        public void Up(int finger) { }
    }

    private static byte[] Capture(Mat rgba)
    {
        using var bgr = rgba.CvtColor(ColorConversionCodes.RGBA2BGR);
        return Simulation.ToCapture(bgr);
    }
    private static bool Contains(Rect area, ScreenPoint point) => area.Contains(new Point(point.X, point.Y));
    private static double Milliseconds(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
