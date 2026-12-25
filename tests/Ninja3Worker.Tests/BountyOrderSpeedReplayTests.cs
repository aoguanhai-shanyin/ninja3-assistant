using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BountyOrderSpeedReplayTests
{
    private const string Folder = "tests/fixtures/evidence/2026-12-20/bounty-185/";
    private const string Card = "080620-590", Success = "080621-360", SuccessLater = "080622-146", Full = "080538-433";
    private static readonly ReplayStep[] Steps =
    [
        new("080519-713", 155, 675), new("080524-388", 1025, 155), new("080526-719", 930, 400),
        new("080529-850", 978, 171), new("080613-551", 1146, 171),
        new(Card, 382, 307, 3, SlideIn), new(Full, 401, 307, 3), new(Full, 401, 307, 3),
        new("080622-938", 1110, 664), new("080626-854")
    ];

    [LocalReplay]
    public async Task SOrderTracksSlidingCardStopsOnSuccessAndReadiesOnTheFirstFreshRoomFrame()
    {
        var frames = Steps.Select(Capture).ToArray();
        var device = new ReplayDevice(Steps, frames);
        var messages = new List<string>();
        await using var ocr = new OcrQueue(Assets);
        using var rank = new BountyBadgeMatcher(Assets);
        using var bounty = new DailyBounty(Assets, ocr, 'S', rank, activeInvite: true, passiveInvite: false,
            status: messages.Add, joinInterval: 30);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        int room = Steps.Length - 2;
        for (int i = 0; i < room; i++)
        {
            var step = Steps[i];
            long until = Qpc.Now + Qpc.Milliseconds(step.File is Card or Full ? 1500 : 12_000);
            while (device.Index == i && touch.Fault is null && !bounty.Completion.IsCompleted && Qpc.Now < until)
                await Feed(frames[i]);
            Assert.Null(touch.Fault);
            Assert.True(device.Index == i + 1, $"Step {i}, {step.File}, {bounty.Scene}: {string.Join(" / ", messages)}");
        }

        // A successful join must remain latched after the toast fades, even if the old card is still visible.
        foreach (var pixels in new[] { Capture(new(Success)), Capture(new(SuccessLater)), frames[room - 1] })
        {
            await Feed(pixels);
            Assert.Null(touch.Fault);
            Assert.Equal(room, device.Index);
        }

        // ChangeScene retires the first generation. The next room frame can press Ready without waiting for OCR.
        long beforeRoom = ocr.Submissions;
        await Feed(frames[room]);
        Assert.Equal(GameScene.TeamRoom, bounty.Scene);
        Assert.Equal(CaptureContext.Responsive, bounty.CaptureMode);
        Assert.Equal(beforeRoom, ocr.Submissions);
        Assert.Equal(room, device.Index);
        await Feed(frames[room]);
        long release = Qpc.Now + Qpc.Milliseconds(800);
        while (device.Index == room && touch.Fault is null && Qpc.Now < release) await Task.Delay(10);
        Assert.Null(touch.Fault);
        Assert.Equal(room + 1, device.Index);
        for (int i = 0; i < 4; i++) await Feed(frames[^1]);
        Assert.Null(touch.Fault);
        Assert.False(bounty.Completion.IsCompleted);

        async Task Feed(byte[] frame)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            bounty.Recognize(stamp, frame);
            bounty.Decide(stamp, touch);
            await Task.Delay(45);
        }
    }

    [LocalReplay(Success, SuccessLater, Full)]
    public void SuccessfulJoinNoticeIsDistinctFromAFullRoom()
    {
        using var reader = new GameScreenReader(Assets, navigation: true, bountyBoard: true, dailyBounty: true);
        using var rank = new BountyBadgeMatcher(Assets);
        long sequence = 0;
        Assert.Equal(JoinFeedback.Joined, Read(Success));
        Assert.Equal(JoinFeedback.Joined, Read(SuccessLater));
        Assert.Equal(JoinFeedback.RoomFull, Read(Full));

        JoinFeedback Read(string name)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
            var board = reader.ReadBountyBoard(new(++sequence, 1, Qpc.Now), image, rank, reverse: false, rgba: false);
            Assert.True(board.HasValue, name);
            return board.Value.Feedback;
        }
    }

    [LocalReplay(true, Card)]
    public async Task BothSBoardsUseTheConfiguredWatchRateForRefresh()
    {
        var rates = new CaptureRates(3, 17, 41);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var badge = new BountyBadgeMatcher(Assets);
        using var daily = new DailyBounty(Assets, ocr, 'S', badge, activeInvite: true, passiveInvite: false);
        using var board = SimulatedReverse();
        var rank = new BountyBadgeMatcher(Assets);
        var vision = await HayabusaVisionSession.LoadAsync(InstalledAssets, offlineCpu: true);
        using var reverse = new ReverseBounty(Assets, rank, vision, 30, () => { }, ocr);

        Assert.Equal(3, rates.For(daily.CaptureMode));
        Assert.Equal(3, rates.For(reverse.CaptureMode));
        daily.Recognize(new(1, 1, Qpc.Now), Capture(new(Card)));
        reverse.Recognize(new(1, 1, Qpc.Now), SimulationReplay.ToCapture(board));
        Assert.Equal(17, rates.For(daily.CaptureMode));
        Assert.Equal(17, rates.For(reverse.CaptureMode));
    }

    [LocalReplay(Card)]
    public void SimulatedReverseOnlyShortcutsTheTwoAlignedPositionsWithARealButton()
    {
        using var probe = new ReverseProbe();
        foreach (int shift in new[] { 0, -19, -9, 16, 19 })
        {
            using var image = SimulatedReverse();
            ShiftCard(image, shift);
            // The last shift puts the S outside the 110x75 search window. At +16
            // the badge still fits, but the button needs the full card search.
            ScreenPoint? expected = shift == 19 ? null : new(401 + shift, 307);
            probe.Check(image, expected, scans: shift is 0 or -19 ? 0 : 1);
        }

        using var other = SimulatedReverse();
        Cv2.Rectangle(other, new Rect(344, 267, 94, 80), new Scalar(171, 210, 243), -1);
        using var clipped = other.Clone();
        Patch(clipped, "join-bottom", 371, 305);
        probe.Check(clipped, new(401, 307), scans: 1); // The remaining bottom fragment is centered at y=323.
        Patch(other, "join", 738, 272);
        probe.Check(other, null, scans: 1); // S on card one cannot authorize the button on card two.
        Patch(other, "rank-s", 479, 188);
        probe.Check(other, new(771, 307), scans: 1);
    }

    [LocalReplay(true, Card, Full, Success)]
    public async Task ReverseKeepsPressingOnFullRefreshesOnDisbandAndStopsOnSuccess()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var rank = new BountyBadgeMatcher(Assets);
        var vision = await HayabusaVisionSession.LoadAsync(InstalledAssets, offlineCpu: true);
        using var reverse = new ReverseBounty(Assets, rank, vision, 30, () => { }, ocr);
        using var card = SimulatedReverse();
        using var full = SimulatedReverse(Full);
        using var disbanded = SimulatedReverse();
        Patch(disbanded, "join-disbanded", 488, 241);
        using var success = SimulatedReverse(Success);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        foreach (var image in new[] { card, card, full, full, disbanded, card, success, card })
        {
            var pixels = SimulationReplay.ToCapture(image);
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            reverse.Recognize(stamp, pixels);
            reverse.Decide(stamp, touch);
            await Task.Delay(55);
            Assert.Null(touch.Fault);
        }

        ScreenPoint join = new(401, 307);
        Assert.Equal([join, join, join, new(1146, 171), join], device.Presses.ToArray());
    }

    [LocalReplay(Card)]
    public void SimulatedReverseSwitchesBetweenFirstAndSixthCardOnConsecutiveFrames()
    {
        using var probe = new ReverseProbe();
        using var first = SimulatedReverse();
        using var sixth = first.Clone();
        foreach (int y in new[] { 185, 361 })
            foreach (int x in new[] { 90, 460, 830 })
                Cv2.Rectangle(sixth, new Rect(x, y, 110, 75), new Scalar(171, 210, 243), -1);
        Patch(sixth, "rank-s", 849, 364);
        Patch(sixth, "join", 1108, 448);

        Assert.Equal(new ScreenPoint(401, 307), probe.Read(first)?.JoinS);
        probe.Check(sixth, new(1141, 483), scans: 1);
        probe.Check(first, new(401, 307), scans: 0);
    }

    [LocalReplay(Card)]
    public void SlotSearchMatchesFullResolutionAtEdgesAndAcrossChangingFrames()
    {
        using var matcher = new BountyBadgeMatcher(Assets);
        using var reference = Cv2.ImRead(Path.Combine(Assets, "rank-s.png"), ImreadModes.Grayscale);
        using var badge = reference.SubMat(new Rect(0, 0, 74, 45));
        using var image = new Mat(720, 1280, MatType.CV_8UC1);
        ScreenPoint[] slots = [new(90, 185), new(460, 185), new(830, 185), new(90, 361), new(460, 361), new(830, 361)];
        var random = new Random(20261225);
        for (int i = 0; i < 25; i++)
        {
            image.SetTo(Scalar.All(random.Next(256)));
            for (int j = 0; j < slots.Length; j++)
            {
                if ((i + j) % 5 == 0) continue;
                int x = i < 4 ? i % 2 * 36 : random.Next(37);
                int y = i < 4 ? i / 2 * 30 : random.Next(31);
                using var area = image.SubMat(new Rect(slots[j].X + x, slots[j].Y + y, badge.Cols, badge.Rows));
                badge.ConvertTo(area, MatType.CV_8UC1, 1, i < 4 ? 0 : random.Next(-40, 41));
            }
            var expected = matcher.Errors(image, slots);
            for (int slot = 0; slot < slots.Length; slot++)
            {
                Assert.Equal(expected[slot] < .012f, matcher.IsS(image, slots[slot], slot));
                Assert.Equal(expected[slot] < .012f, matcher.IsS(image, slots[slot], slot));
            }
        }
    }

    [LocalReplay(Card)]
    public void SimulatedReverseKeepsTheFullSearchCutoffForMarginalBadges()
    {
        using var probe = new ReverseProbe();
        using var source = Cv2.ImRead(Path.Combine(Assets, "rank-s.png"));
        using var gray = source.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var image = SimulatedReverse();
        // A constant grayscale distance d gives a normalized error of (d/255)^2.
        // These cases straddle the shortcut .009 and the full matcher .012.
        foreach (int distance in new[] { 24, 26, 29 })
        {
            for (int y = 0; y < 45; y++)
                for (int x = 0; x < 74; x++)
                {
                    int value = gray.At<byte>(y, x);
                    byte changed = (byte)(value < 128 ? value + distance : value - distance);
                    image.Set(188 + y, 109 + x, new Vec3b(changed, changed, changed));
                }
            probe.Check(image, distance == 29 ? null : new(401, 307), scans: distance == 24 ? 0 : 1);
        }
    }

    [LocalReplay(Card)]
    public void FirstCardRevalidatesTheTitleAndJoinWhenTheBoardChanges()
    {
        using var probe = new ReverseProbe();
        using var image = SimulatedReverse();
        Assert.Equal(new ScreenPoint(401, 307), probe.Read(image)?.JoinS);
        // Keep the badge, filters and button identical. A previous title is not evidence for this frame.
        Cv2.Rectangle(image, new Rect(80, 0, 340, 120), Scalar.Black, -1);
        Assert.Null(probe.Read(image));
        Patch(image, "board-title", 110, 15);
        Assert.Equal(new ScreenPoint(401, 307), probe.Read(image)?.JoinS);
        Cv2.Rectangle(image, new Rect(80, 0, 340, 120), Scalar.Black, -1);
        Patch(image, "board-title", 120, 15);
        Assert.Equal(new ScreenPoint(401, 307), probe.Read(image)?.JoinS);
        Cv2.Rectangle(image, new Rect(335, 255, 120, 100), Scalar.White, -1);
        Assert.Null(probe.Read(image)?.JoinS);
        Patch(image, "join", 349, 272);
        Assert.Equal(new ScreenPoint(382, 307), probe.Read(image)?.JoinS);
    }

    [LocalReplay(Card)]
    public void BothLiveBoardsRejectAnABadgeInThePreviouslyVerifiedSCard()
    {
        using var probe = new ReverseProbe();
        using var reverse = SimulatedReverse();
        probe.Check(reverse, new(401, 307), scans: 0);
        ReplaceWithA(reverse);
        probe.Check(reverse, null, scans: 1);

        using var daily = Cv2.ImRead(Path.Combine(Root!, Folder, Card + ".png"));
        using var reader = new GameScreenReader(Assets, navigation: true, bountyBoard: true, dailyBounty: true);
        using var rank = new BountyBadgeMatcher(Assets);
        Assert.Equal(new ScreenPoint(401, 307), ReadDaily(1).JoinS);
        ReplaceWithA(daily);
        Assert.Null(ReadDaily(2).JoinS);

        BountyBoard ReadDaily(long sequence)
        {
            var board = reader.ReadLiveBountyBoard(new(sequence, 1, Qpc.Now), SimulationReplay.ToCapture(daily),
                rank, reverse: false, checkRefreshOnCard: false);
            Assert.True(board.HasValue);
            Assert.True(board.Value.ShowsOnlyS(reverse: false));
            Assert.Equal(JoinFeedback.None, board.Value.Feedback);
            return board.Value;
        }

        static void ReplaceWithA(Mat image)
        {
            Cv2.Rectangle(image, new Rect(90, 185, 110, 75), new Scalar(186, 188, 226), -1);
            Patch(image, "bounty-daily/rank-A", 109, 188);
        }
    }

    [LocalReplay(Card)]
    public void SimulatedReverseRequiresItsOwnTitleUnobstructedBoardAndOnlySFilter()
    {
        using var probe = new ReverseProbe();
        using var daily = Cv2.ImRead(Path.Combine(Root!, Folder, Card + ".png"));
        Assert.Null(probe.Read(daily));
        using var invite = SimulatedReverse();
        invite.Set(523, 401, new Vec3b(244, 176, 36));
        invite.Set(523, 747, new Vec3b(35, 181, 241));
        Assert.Null(probe.Read(invite));
        foreach (int x in new[] { 766, 876, 978 })
        {
            using var image = SimulatedReverse();
            var wrong = x == 876 ? new Scalar(154, 201, 238) : new Scalar(11, 42, 97);
            Cv2.Rectangle(image, new Rect(x - 3, 168, 7, 7), wrong, -1);
            probe.Check(image, null, scans: 0, onlyS: false);
        }
    }

    [LocalReplay(Card, Full, Success)]
    public void SimulatedReverseOnlyKeepsTheSButtonForAFullRoom()
    {
        using var probe = new ReverseProbe();
        using var full = SimulatedReverse(Full);
        using var joined = SimulatedReverse(Success);
        probe.Check(full, new(401, 307), scans: 0, feedback: JoinFeedback.RoomFull);
        Cv2.Rectangle(full, new Rect(335, 255, 120, 100), Scalar.White, -1);
        probe.Check(full, null, scans: 1, feedback: JoinFeedback.RoomFull);
        probe.Check(joined, null, scans: 0, feedback: JoinFeedback.Joined);
        foreach (string notice in new[] { "join-closed", "join-disbanded", "bounty-daily/order-join-started" })
        {
            using var image = SimulatedReverse();
            Patch(image, notice, 465, 239);
            probe.Check(image, null, scans: 0, feedback: JoinFeedback.Unavailable);
        }
    }

    [LocalReplay(Card, Full)]
    public void BothBoardsRecognizeTheAnimatedFullNoticeAndStopForOtherText()
    {
        using var probe = new ReverseProbe();
        using var reader = new GameScreenReader(Assets, navigation: true, bountyBoard: true, dailyBounty: true);
        using var rank = new BountyBadgeMatcher(Assets);
        using var full = Cv2.ImRead(Path.Combine(Root!, Folder, Full + ".png"));
        using var notice = full.SubMat(new Rect(281, 234, 718, 51));
        long sequence = 0;
        foreach (double scale in new[] { .84, .90, .96, 1, 1.04, 1.12, 1.25 })
        {
            using var scaled = new Mat();
            Cv2.Resize(notice, scaled, default, scale, scale);
            Check(scaled, JoinFeedback.RoomFull);
        }

        using var unknown = notice.Clone();
        Cv2.Flip(unknown, unknown, FlipMode.Y);
        Check(unknown, JoinFeedback.Unavailable);

        void Check(Mat banner, JoinFeedback expected)
        {
            using var daily = Cv2.ImRead(Path.Combine(Root!, Folder, Card + ".png"));
            using var reverse = SimulatedReverse();
            var area = new Rect(640 - banner.Width / 2, 259 - banner.Height / 2, banner.Width, banner.Height);
            using var dailyBanner = daily.SubMat(area);
            using var reverseBanner = reverse.SubMat(area);
            banner.CopyTo(dailyBanner);
            banner.CopyTo(reverseBanner);
            var order = reader.ReadLiveBountyBoard(new(++sequence, 1, Qpc.Now), SimulationReplay.ToCapture(daily),
                rank, reverse: false, checkRefreshOnCard: false);
            foreach (var board in new[] { order, probe.Read(reverse) })
            {
                Assert.True(board.HasValue);
                Assert.Equal(expected, board.Value.Feedback);
                Assert.Equal(expected == JoinFeedback.RoomFull ? new ScreenPoint(401, 307) : null, board.Value.JoinS);
            }
        }
    }

    // These are simulated reverse boards, derived from the 185 daily bounty captures.
    // The reverse title, unchecked A filter, active refresh and join art are composited.
    private static Mat SimulatedReverse(string name = Card)
    {
        var image = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
        Patch(image, "board-title", 110, 15);
        using var off = image.SubMat(new Rect(962, 155, 33, 33));
        using var a = image.SubMat(new Rect(750, 155, 33, 33));
        off.CopyTo(a);
        Patch(image, "refresh", 1090, 151);
        Patch(image, "join", 368, 272);
        return image;
    }

    private static void Patch(Mat image, string name, int x, int y)
    {
        using var template = Cv2.ImRead(Path.Combine(Assets, name + ".png"));
        Assert.False(template.Empty(), name);
        using var area = image.SubMat(new Rect(x, y, template.Width, template.Height));
        template.CopyTo(area);
    }

    // Count entries into the slot search, not the number of cards before the first hit.
    private sealed class ReverseProbe : IBountyRankMatcher, IDisposable
    {
        private readonly GameScreenReader reader = new(Assets, navigation: true, bountyBoard: true,
            reverseBounty: true, dailyBounty: true);
        private readonly BountyBadgeMatcher reference = new(Assets);
        private static readonly ScreenPoint Refresh = new(1146, 171);
        private int scans;
        private long sequence;

        public bool AlignedSFromCapture(Mat bottomUp, ScreenPoint point) => reference.AlignedSFromCapture(bottomUp, point);

        public bool IsS(Mat gray, ScreenPoint point, int slot)
        {
            if (slot == 0) scans++;
            return reference.IsS(gray, point, slot);
        }

        public BountyBoard? Read(Mat image, bool checkRefresh = false) =>
            reader.ReadLiveBountyBoard(new(++sequence, 1, Qpc.Now), SimulationReplay.ToCapture(image), this,
                reverse: true, checkRefreshOnCard: checkRefresh);

        public void Check(Mat image, ScreenPoint? expected, int scans, bool onlyS = true,
            JoinFeedback feedback = JoinFeedback.None)
        {
            int before = this.scans;
            var live = Read(image);
            Assert.True(live.HasValue);
            Assert.Equal(onlyS, live.Value.ShowsOnlyS(reverse: true));
            Assert.Equal(feedback, live.Value.Feedback);
            Assert.Equal(expected, live.Value.JoinS);
            Assert.Equal(expected.HasValue ? null : Refresh, live.Value.Refresh);
            Assert.Equal(scans, this.scans - before);

            before = this.scans;
            var full = Read(image, checkRefresh: true);
            Assert.True(full.HasValue);
            Assert.Equal(expected, full.Value.JoinS);
            Assert.Equal(Refresh, full.Value.Refresh);
            Assert.Equal(feedback, full.Value.Feedback);
            Assert.Equal(onlyS && feedback is JoinFeedback.None or JoinFeedback.RoomFull ? 1 : 0, this.scans - before);
        }

        public void Dispose()
        {
            reference.Dispose();
            reader.Dispose();
        }
    }

    // The SDK logged (382,307) during the slide. Recreate the missing intermediate position
    // from the same S card that settles at (401,307), keeping the counter and filters untouched.
    private static void SlideIn(Mat image) => ShiftCard(image, -19);

    private static void ShiftCard(Mat image, int shift)
    {
        using var source = new Mat(image, new Rect(93, 188, 380, 192));
        using var copy = source.Clone();
        using var destination = new Mat(image, new Rect(93 + shift, 188, 380, 192));
        copy.CopyTo(destination);
    }

    private static byte[] Capture(ReplayStep step)
    {
        using var image = Cv2.ImRead(Path.Combine(Root!, Folder, step.File + ".png"));
        step.Compose?.Invoke(image);
        return SimulationReplay.ToCapture(image);
    }

    private static readonly string? Root = FindRepository();
    private static string Assets => Path.Combine(Root!, "assets");
    private static string InstalledAssets => Path.Combine(Root!, "dist/Ninja3Assistant/worker/assets");

    private static string? FindRepository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
        return null;
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute(bool withCombatModel, params string[] names) : this(names)
        {
            if (withCombatModel && Root is not null && !File.Exists(Path.Combine(InstalledAssets, "hayabusa-player.onnx")))
                Skip = "需要本地发布包的逆袭战斗模型。";
        }

        public LocalReplayAttribute(params string[] names)
        {
            bool full = names.Length == 0;
            if (full) names = [.. Steps.Select(step => step.File), Success, SuccessLater];
            if (Root is not { } root || names.Any(name => !File.Exists(Path.Combine(root, Folder, name + ".png"))) ||
                !File.Exists(Path.Combine(Assets, "rank-s.png")) ||
                !File.Exists(Path.Combine(Assets, "bounty-daily/order-join-success.png")) ||
                full && new[] { "det.onnx", "rec.onnx", "characters.txt" }
                    .Any(file => !File.Exists(Path.Combine(Assets, "ocr/ppocrv6-small", file))))
                Skip = "需要本地 185 抢 S 级召令实拍和识别素材。";
        }
    }
}
