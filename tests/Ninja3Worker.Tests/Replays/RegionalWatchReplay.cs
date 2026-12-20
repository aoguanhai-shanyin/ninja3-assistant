using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class RegionalWatchReplay
{
    private static readonly Rect JoinButton = new(413, 537, 178, 41);

    public static async Task<object> Verify(string root, string assets)
    {
        const string positiveFile = "tests/fixtures/experiments/2026-11-30/regional-boss-missed/live-card.png";
        const string expiredFile = "tests/fixtures/experiments/2026-11-27/regional-boss/current-screen.png";
        const string textFile = "tests/fixtures/experiments/2026-11-27/regional-boss-listening/live-region-listening.png";
        const string familyFile = "tests/fixtures/experiments/2026-11-27/regional-boss-listening/current.png";
        const string followupFile = "tests/fixtures/experiments/2026-11-30/regional-boss-followup/instance1-175617.png";
        const string familyInviteFile = "tests/fixtures/experiments/2026-11-30/family-invite-misrecognition/instance1-172911.png";
        const string roomFailureFile = "tests/fixtures/experiments/2026-11-30/regional-boss-followup/room-join-failed.png";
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

        using var followup = Read(followupFile);
        Rect followupButton = new(413, 546, 178, 41);
        var followupHit = watch.Find(followup);
        Check(followupHit is { } followupPoint && Contains(followupButton, followupPoint),
            $"The independent live recruitment frame did not locate its join button: {followupHit}.");
        CheckBottomUp(followup, followupHit, "independent native recruitment card");
        using var roomFailure = Read(roomFailureFile);
        using var beforeRoomFailure = roomFailure.Clone();
        // Remove the toast above the lower recruitment without changing its card or sender.
        Cv2.Rectangle(beforeRoomFailure, new Rect(270, 235, 740, 54), cream, -1);
        Rect failedRoomButton = new(413, 551, 178, 41);
        var failedRoomHit = watch.Find(beforeRoomFailure);
        Check(failedRoomHit is { } failedPoint && Contains(failedRoomButton, failedPoint) &&
            watch.Find(roomFailure) == failedRoomHit, "The real failure notice must leave its lower join button recognizable.");
        using var familyInvite = Read(familyInviteFile);
        Check(RegionalBossChat.Visible(familyInvite, rgba: true) && RegionalWatch.RegionSelected(familyInvite),
            "The native family invitation must be visible in the selected regional channel.");
        CheckBottomUp(familyInvite, null, "native family invitation in regional chat");
        using var withoutButtonLabel = positive.Clone();
        Vec4b gold = positive.At<Vec4b>(548, 440);
        Cv2.Rectangle(withoutButtonLabel, new Rect(454, 548, 102, 24),
            new Scalar(gold.Item0, gold.Item1, gold.Item2, gold.Item3), -1);
        CheckBottomUp(withoutButtonLabel, null, "gold button with its label erased");

        using var full = positive.Clone();
        Cv2.Rectangle(full, new Rect(369, 551, 8, 16), new Scalar(242, 242, 242, 255), -1);
        using (var five = new Mat(positive, new Rect(385, 552, 9, 15)))
        using (var firstDigit = new Mat(full, new Rect(369, 552, 9, 15)))
            five.CopyTo(firstDigit);
        using var newer = full.Clone();
        using (var name = new Mat(full, new Rect(94, 173, 110, 26)))
        using (var sender = new Mat(newer, new Rect(94, 350, 110, 26)))
            name.CopyTo(sender);
        using var movedNewer = newer.Clone();
        Rect liveCard = new(90, 343, 614, 262);
        Cv2.Rectangle(movedNewer, liveCard, cream, -1);
        CopyCard(newer, movedNewer, new Rect(liveCard.X, liveCard.Y + 28, liveCard.Width, liveCard.Height));
        Check(watch.Find(movedNewer) is { } movedPoint && Contains(
            new Rect(JoinButton.X, JoinButton.Y + 28, JoinButton.Width, JoinButton.Height), movedPoint),
            "The relocated full card is not visually joinable and cannot test terminal suppression.");
        using var fullAboveNew = newer.Clone();
        Rect upperCard = new(liveCard.X, 70, liveCard.Width, liveCard.Height);
        CopyCard(full, fullAboveNew, upperCard);

        using var shifted = positive.Clone();
        Cv2.Rectangle(shifted, liveCard, cream, -1);
        CopyCard(positive, shifted, new Rect(liveCard.X, liveCard.Y - 100, liveCard.Width, liveCard.Height));
        var shiftedHit = watch.Find(shifted);
        Check(hit is { } first && shiftedHit is { } moved && Math.Abs(first.X - moved.X) <= 3 &&
            Math.Abs(first.Y - 100 - moved.Y) <= 3,
            $"The shifted card did not retain its actual vertical position: {hit} -> {shiftedHit}.");
        using var withoutTitle = positive.Clone();
        var goldLow = new Scalar(201, 141, 0, 0);
        var goldHigh = new Scalar(255, 255, 144, 255);
        using (var title = new Mat(withoutTitle, new Rect(282, 395, 103, 39)))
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

        string derived = Path.Combine(root, "data/experiments/2026-11-30/regional-watch-dual-template/fixtures");
        Directory.CreateDirectory(derived);
        Save(empty, "empty-regional-chat.png");
        Save(shifted, "card-up-100.png");
        Save(withoutTitle, "join-without-boss-title.png");
        Save(withoutButtonLabel, "join-without-button-label.png");
        Save(transition, "invitation-pixels-without-invite.png");
        byte[] emptyPixels = Capture(empty), positivePixels = Capture(positive), shiftedPixels = Capture(shifted);
        var directory = Directory.CreateTempSubdirectory("ninja3-regional-watch-");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1000);
        try
        {
            object regionalFeedback = VerifyFeedbackModes();
            object transitionProof = await RejectTransition();
            object originalTiming = await SingleFrame(positivePixels, JoinButton, 1);
            object shiftedTiming = await SingleFrame(shiftedPixels,
                new Rect(JoinButton.X, JoinButton.Y - 100, JoinButton.Width, JoinButton.Height), 2);
            object sameMaskTiming = await SingleFrame(positivePixels, JoinButton, 4, Capture(withoutTitle));
            object followupTiming = await SingleFrame(Capture(followup), followupButton, 5, Capture(familyInvite));
            object disbanded = await RetryJoin("join-disbanded", 6);
            object started = await RetryJoin("bounty-daily/order-join-started", 7);
            object admitted = await RetryJoin("bounty-daily/order-join-success", 8);
            object quietSwitch = await RetryJoin(null, 11, switchCards: true);
            object fullSwitch = await RetryJoin("warm-snow/multi-join-full", 12, switchCards: true);
            object noticeOnSwitch = await RetryJoin("join-disbanded", 9, switchCards: true);
            object failedRoom = await RejectRoomFailure();
            var metrics = ProtocolJson.ToElement(ocr.Metrics());
            Check(metrics.GetProperty("recognition").GetProperty("count").GetInt64() == 0 &&
                metrics.GetProperty("wait").GetProperty("count").GetInt64() == 0,
                "The regional watch submitted OCR work.");
            return new { verified = true, gameInput = "timestamped mock only", singleCardFrames = 1,
                maximumFeedToDownMs = 200, transitionProof, originalTiming, shiftedTiming, sameMaskTiming, followupTiming,
                retries = new { disbanded, started, admitted, quietSwitch, fullSwitch, noticeOnSwitch, failedRoom },
                regionalFeedback, ocr = metrics,
                recognition = new { positive = hit, shifted = shiftedHit, followup = followupHit, expiredRejected = true,
                    textOnlyRejected = true, familyVideoRejected = true, missingBossTitleRejected = true,
                    familyInviteInRegionRejected = true, missingButtonLabelRejected = true, bottomUpParity = true },
                sources = new { positiveFile, expiredFile, textFile, familyFile, followupFile, familyInviteFile, roomFailureFile },
                derivedFixtures = new { directory = derived, synthetic = true,
                    scope = "The real card was moved up 100 pixels; its original position was erased. " +
                        "Negative cases erase either the title or only the gold button label. " +
                        "Retry cases derive a full roster, notice and sender. The room-failure case erases the native toast for its before and after inputs." } };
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

        object VerifyFeedbackModes()
        {
            using var reader = new GameScreenReader(assets, bountyBoard: true, regionalChat: true);
            using var frame = positive.Clone();
            Check(reader.ReadRegionalJoinFeedback(frame) == JoinFeedback.None,
                "The unmodified regional chat already has join feedback.");
            using var started = Cv2.ImRead(Path.Combine(assets, "bounty-daily/order-join-started.png"), ImreadModes.Grayscale);
            using var words = new Mat(started, new Rect(4, 4, started.Width - 8, 27));
            using var tail = words.Resize(default, .365, .365);
            using (var patch = new Mat(frame, new Rect(570, 315, tail.Width, tail.Height)))
                Cv2.CvtColor(tail, patch, ColorConversionCodes.GRAY2RGBA);
            Check(reader.ReadRegionalJoinFeedback(frame) == JoinFeedback.Unavailable,
                "Changing only the lower legacy notice strip did not invalidate the full feedback scan.");
            Check(reader.ReadRegionalJoinFeedback(frame, includeBountyFeedback: false) == JoinFeedback.None &&
                reader.ReadRegionalJoinFeedback(frame) == JoinFeedback.Unavailable,
                "Switching narrow and full feedback modes reused the wrong result for identical pixels.");
            frame.Set(420, 900, new Vec4b(1, 2, 3, 255));
            Check(reader.ReadRegionalJoinFeedback(frame) == JoinFeedback.Unavailable,
                "A pixel outside both feedback regions changed the full result.");
            using var bottomUp = new Mat();
            Cv2.Flip(frame, bottomUp, FlipMode.X);
            Check(reader.ReadRegionalJoinFeedback(bottomUp, bottomUp: true) == JoinFeedback.Unavailable,
                "Bottom-up feedback lost the lower legacy notice.");
            Check(reader.ReadRegionalJoinFeedback(roomFailure, includeBountyFeedback: false) == JoinFeedback.RoomFailed &&
                reader.ReadRegionalJoinFeedback(roomFailure, includeBountyFeedback: false) == JoinFeedback.RoomFailed &&
                reader.ReadRegionalJoinFeedback(beforeRoomFailure, includeBountyFeedback: false) == JoinFeedback.None,
                "The narrow first-candidate scan did not recognize, retain or clear the real room-failure notice.");
            return new { fullTailInvalidated = true, identicalPixelsSwitchedScopes = true,
                outsidePixelIgnored = true, bottomUpParity = true, narrowFailureAppearedAndCleared = true };
        }

        async Task<object> RejectTransition()
        {
            var progress = new DailyProgress(directory.FullName, 3, directory.FullName);
            var device = new TimedTouch();
            using var touch = new TouchLoop(device);
            using var policy = new RegionalBoss(assets, progress);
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
            using var policy = new RegionalBoss(assets, progress);
            await touch.Initialized;
            long sequence = 0;
            var warmup = Stopwatch.StartNew();
            do
            {
                Check(touch.TryStamp(++sequence, out var frame), "Mock watch refused a warmup frame.");
                policy.Recognize(frame, warmupPixels ?? emptyPixels);
                if (touch.IsCurrent(frame)) policy.Decide(frame, touch);
                Check(touch.Fault is null && device.Presses.IsEmpty && !policy.Completion.IsCompleted,
                    "The negative-frame warmup clicked, faulted or completed.");
                await Task.Delay(10);
            } while (warmup.ElapsedMilliseconds < 1200);
            var before = ProtocolJson.ToElement(ocr.Metrics());
            Check(before.GetProperty("recognition").GetProperty("count").GetInt64() == 0 &&
                before.GetProperty("wait").GetProperty("count").GetInt64() == 0,
                "Negative-frame warmup submitted OCR work.");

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
            Press[] taps = device.Presses.ToArray();
            double lastMs = Milliseconds(cardFrame.CapturedAt, taps[^1].At);
            Check(touch.Fault is null && taps.Length is >= 10 and <= 34 && lastMs is > 650 and <= 1000 &&
                taps.All(press => Contains(expected, press.Point)) && !policy.Completion.IsCompleted &&
                progress.ReadRegionalBossWins(DailyProgress.GameDay(DateTimeOffset.UtcNow)) == 0,
                $"A single card must schedule a bounded burst. Got {taps.Length} taps ending at {lastMs:F1} ms.");
            var after = ProtocolJson.ToElement(ocr.Metrics());
            Check(after.GetProperty("recognition").GetProperty("count").GetInt64() == 0 &&
                after.GetProperty("wait").GetProperty("count").GetInt64() == 0,
                "The first-card join relied on or submitted delayed OCR.");
            return new { expected, down = down.Point, cardFramesFed = 1,
                burst = new { count = taps.Length, lastMs, meanIntervalMs = Milliseconds(down.At, taps[^1].At) / (taps.Length - 1) },
                stampMs = Milliseconds(feed, recognize), recognizeMs = Milliseconds(recognize, recognized),
                decideMs = Milliseconds(recognized, decided), decideStartToDownMs = Milliseconds(recognized, down.At),
                postDecideWaitMs = Math.Max(0, Milliseconds(decided, down.At)),
                downDuringDecide = down.At < decided, feedToDownMs = Milliseconds(feed, down.At), ocr = after };
        }

        async Task<object> RejectRoomFailure()
        {
            var progress = new DailyProgress(directory.FullName, 10, directory.FullName);
            var device = new TimedTouch();
            using var touch = new TouchLoop(device);
            long now = Qpc.Now, sequence = 0;
            const int interval = 89;
            List<string> status = [];
            using var policy = new RegionalBoss(assets, progress, status: status.Add, clock: () => now, joinInterval: interval);
            await touch.Initialized;
            byte[] clean = Capture(beforeRoomFailure), failure = Capture(roomFailure);
            await FeedAndCheck(emptyPixels, 0);
            Check(policy.CaptureRate == 30, "Idle selected regional chat must use 30 Hz.");
            await FeedAndCheck(clean, 1, failedRoomHit);
            Check(policy.CaptureRate == FrameLoop.FullRate, "The first tapped card must use full-rate capture.");
            now += Qpc.Milliseconds(interval);
            await FeedAndCheck(failure, 1);
            Check(policy.CaptureRate == FrameLoop.FullRate, "Room failure feedback must use full-rate capture.");
            Check(status.Contains("加入多人战房间失败，停止尝试该条地区首领招募。"),
                $"The real room failure was not recognized: {string.Join('|', status)}.");
            now += Qpc.Milliseconds(interval);
            await FeedAndCheck(failure, 1);
            now += Qpc.Milliseconds(interval);
            await FeedAndCheck(clean, 1);
            Check(policy.CaptureRate == 30, "An old rejected card without feedback must return to idle capture.");
            await FeedAndCheck(Capture(followup), 2, followupHit);
            Check(policy.CaptureRate == FrameLoop.FullRate, "A fresh card after failure must restore full-rate capture.");
            return new { realRoomFailure = true, sameCardRetried = false, otherCardTappedOnFirstFrame = true,
                idleCaptureHz = 30, activeCaptureHz = FrameLoop.FullRate };

            async Task FeedAndCheck(byte[] pixels, int expected, ScreenPoint? point = null)
            {
                Check(touch.TryStamp(++sequence, out var frame), "Mock watch refused a room failure frame.");
                policy.Recognize(frame, pixels);
                if (touch.IsCurrent(frame)) policy.Decide(frame, touch);
                if (point is null) await Task.Delay(30);
                else
                {
                    var timeout = Stopwatch.StartNew();
                    while (device.Presses.Count < expected && timeout.ElapsedMilliseconds < 300)
                        await Task.Delay(5);
                }
                Check(touch.Fault is null && !policy.Completion.IsCompleted && device.Presses.Count == expected &&
                    (point is null || device.Presses.Last().Point == point),
                    $"Unexpected clicks in real room failure replay: {string.Join(',', device.Presses.Select(press => press.Point))}.");
            }
        }

        byte[] WithNotice(Mat cards, string? asset)
        {
            if (asset is null) return Capture(cards);
            using var toast = Cv2.ImRead(Path.Combine(assets, asset + ".png"), ImreadModes.Color);
            Check(!toast.Empty(), $"Missing join feedback fixture: {asset}.");
            var (x, y) = asset switch
            {
                "warm-snow/multi-join-full" => (453, 244),
                "bounty-daily/order-join-success" => (573, 237),
                _ => (460, 237)
            };
            using var feedback = cards.Clone();
            using var target = new Mat(feedback, new Rect(x, y, toast.Width, toast.Height));
            Cv2.CvtColor(toast, target, ColorConversionCodes.BGR2RGBA);
            return Capture(feedback);
        }

        async Task<object> RetryJoin(string? noticeAsset, int index, bool switchCards = false)
        {
            const string roomFull = "warm-snow/multi-join-full";
            byte[] fullPixels = Capture(full), bothPixels = Capture(fullAboveNew);
            byte[] retryPixels = WithNotice(full, roomFull);
            var device = new TimedTouch();
            using var touch = new TouchLoop(device);
            long now = Qpc.Now, sequence = 0;
            const int interval = 30;
            List<string> status = [];
            var progress = new DailyProgress(directory.FullName, index, directory.FullName);
            using var policy = new RegionalBoss(assets, progress, status: status.Add, clock: () => now, joinInterval: interval);
            await touch.Initialized;
            Feed(emptyPixels);
            await ExpectTaps(fullPixels, JoinButton);
            await ExpectTaps(retryPixels, JoinButton);
            now += Qpc.Milliseconds(6000);
            await ExpectTaps(shiftedPixels, new Rect(JoinButton.X, JoinButton.Y - 100, JoinButton.Width, JoinButton.Height));
            Check(Starts() == 1, "A moving card or a silent frame restarted the same recruitment.");
            if (switchCards)
            {
                byte[] onSwitch = WithNotice(fullAboveNew, noticeAsset);
                if (noticeAsset == "join-disbanded")
                {
                    await ExpectStop(onSwitch, "The failed team was still being tapped.");
                    CheckTerminalNotice();
                }
                else await ExpectTaps(onSwitch, JoinButton);
                await ExpectTaps(bothPixels, JoinButton);
                await ExpectTaps(WithNotice(fullAboveNew, roomFull), JoinButton);
                await ExpectStop(fullPixels, "The prior card was allowed to restart.");
                Check(Starts() == 2, "The new attempt was cancelled or the old one restarted.");
                return new { noticeAsset, interval, priorCardSuppressed = true, newestCardTapped = true,
                    firstEligibleFrame = true };
            }

            await ExpectTaps(retryPixels, JoinButton);
            if (noticeAsset == "bounty-daily/order-join-success")
            {
                // Success stops taps, but only room or battle evidence confirms admission.
                await ExpectStop(WithNotice(fullAboveNew, noticeAsset), "A fresh card overrode success.");
                await ExpectStop(bothPixels, "A new card was tapped while waiting for the room.");
                await ExpectStop(retryPixels, "A stale full notice restarted taps after success.");
                return new { noticeAsset, interval, successNoticeStoppedTaps = true };
            }
            await ExpectStop(WithNotice(full, noticeAsset), "The failed card was tapped again.");
            CheckTerminalNotice();
            await ExpectStop(fullPixels, "The rejected card restarted after its notice faded.");
            await ExpectTaps(Capture(movedNewer),
                new Rect(JoinButton.X, JoinButton.Y + 28, JoinButton.Width, JoinButton.Height));
            Check(progress.ReadRegionalBossWins(DailyProgress.GameDay(DateTimeOffset.UtcNow)) == 0,
                "Recruitment retries recorded a win.");
            return new { noticeAsset, interval, otherCardTapped = true };

            int Starts() => status.Count(message => message.StartsWith("正在抢地区首领队伍", StringComparison.Ordinal));
            void CheckTerminalNotice() => Check(status.Any(message =>
                message.StartsWith("地区首领出现非满员提示", StringComparison.Ordinal)),
                $"Regional watch did not recognize terminal notice {noticeAsset}: {string.Join('|', status)}.");

            async Task ExpectStop(byte[] pixels, string message)
            {
                Feed(pixels);
                int expected = device.Presses.Count;
                await Task.Delay(105);
                Check(device.Presses.Count == expected, message);
            }

            void Feed(byte[] pixels)
            {
                Check(touch.TryStamp(++sequence, out var frame), "Mock watch refused a retry frame.");
                policy.Recognize(frame, pixels);
                if (touch.IsCurrent(frame)) policy.Decide(frame, touch);
                Check(touch.Fault is null && !policy.Completion.IsCompleted, "Regional retry faulted or completed.");
            }
            async Task ExpectTaps(byte[] pixels, Rect target)
            {
                Feed(pixels);
                long decided = Qpc.Now;
                int before = device.Presses.Count;
                var timeout = Stopwatch.StartNew();
                while (device.Presses.Count < before + 2 && timeout.ElapsedMilliseconds < 300)
                    await Task.Delay(5);
                Check(device.Presses.Count >= before + 2 &&
                    device.Presses.Where(press => press.At >= decided).All(press => Contains(target, press.Point)),
                    $"Expected continuous regional join taps in {target}, got " +
                    $"{string.Join(',', device.Presses.Select(press => press.Point))}: {string.Join('|', status)}.");
            }
        }
        void CopyCard(Mat original, Mat frame, Rect relocated)
        {
            using var source = new Mat(original, liveCard);
            using var target = new Mat(frame, relocated);
            source.CopyTo(target);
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
        return SimulationReplay.ToCapture(bgr);
    }
    private static bool Contains(Rect area, ScreenPoint point) => area.Contains(new Point(point.X, point.Y));
    private static double Milliseconds(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
