using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyBossInvitationTests
{
    private const string Member = "tests/fixtures/evidence/2026-12-20/weekend-round13-0/131707-260.jpg";
    private const string MemberRight = "tests/fixtures/evidence/2026-12-18/family-abyss-152/204425-014.png";
    private const string Friend = "tests/fixtures/experiments/2026-11-29/bounty-alt-invite/185-popup.png";
    private const string Home = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/152-home.png";
    private const string Hall = "tests/fixtures/evidence/2026-11-29/ocr-static/05-hall.png";
    private const string Room = "tests/fixtures/evidence/2026-12-13/family-boss-152/waiting.png";
    private const string ReadyRoom = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/152-room-ready.png";

    [InviteReplay]
    public void SenderMustBeTheMemberLabelAndNotThePlayerName()
    {
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), systemControlsOnly: true);
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Member));
        using var image = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        Assert.NotNull(reader.ReadFamilyBossDecline(image));
        Assert.True(reader.IsFamilyBossMemberInvitation());
        using var label = new Mat(image, new Rect(90, 210, 100, 30));
        using var name = new Mat(image, new Rect(90, 244, 100, 30));
        label.CopyTo(name);
        Cv2.Rectangle(image, new Rect(139, 210, 51, 30), Scalar.Black, -1);
        Assert.NotNull(reader.ReadFamilyBossDecline(image));
        Assert.False(reader.IsFamilyBossMemberInvitation());
        Cv2.Rectangle(image, new Rect(495, 182, 307, 64), Scalar.Black, -1);
        Assert.Null(reader.ReadFamilyBossDecline(image));
    }

    [InviteReplay]
    public async Task OnlyAnEnabledMemberInviteHandsOffOnceEvenIfThePopupLingers()
    {
        var assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var title = Cv2.ImRead(Path.Combine(assets, "invite-family-boss-title.png"));
        foreach (var (file, enabled, expire, linger) in new[]
        {
            (Member, true, false, true), (MemberRight, true, true, false),
            (Member, false, false, false), (Friend, true, false, false)
        })
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, file));
            if (file == Friend)
            {
                using var banner = new Mat(image, new Rect(640 - title.Width / 2, 211 - title.Height / 2, title.Width, title.Height));
                title.CopyTo(banner);
            }
            var pixels = SimulationReplay.ToCapture(image);
            bool accept = file != Friend && enabled;
            int guests = 0;
            var watch = new Watch();
            using var daily = new DailySequence(_ => { }, stayOnline: true, resumeFamilyBossInvitation: enabled ? () =>
            {
                var guest = new Watch();
                Interlocked.Increment(ref guests);
                return new(guest, guest, guest.Done, () => { });
            } : null);
            daily.Add("地区监听", () => new(watch, watch, watch.Done, () => { }));
            using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets);
            var device = new MockTouch { ExpireOnce = expire ? [new(810, 526)] : null };
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long sequence = 0;
            for (int i = 0; i < 250 && !watch.Started; ++i)
            {
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                daily.Recognize(stamp, []);
                daily.Decide(stamp, touch);
                await Task.Delay(5);
            }
            Assert.True(watch.Started);
            Assert.Equal(enabled, daily.CanAcceptFamilyBossInvitation);
            await Feed(pixels);
            if (accept) Assert.Equal(CaptureContext.Responsive, guard.CaptureMode);
            for (int i = 0; i < 120 && device.DownCount == 0; ++i)
                await Feed(pixels);
            if (accept) Assert.Equal(CaptureContext.Responsive, guard.CaptureMode);
            if (linger)
            {
                await Feed(pixels);
                Assert.Equal(CaptureContext.Responsive, guard.CaptureMode);
                await Task.Delay(1050);
                await Feed(pixels);
                Assert.Equal(CaptureContext.Responsive, guard.CaptureMode);
            }
            using var room = Cv2.ImRead(Path.Combine(Root!, Room));
            await Feed(SimulationReplay.ToCapture(room));
            for (int i = 0; i < 100 && accept && guests == 0; ++i) await Task.Delay(10);
            var point = Assert.Single(device.Presses);
            Assert.InRange(point.X, accept ? 700 : 380, accept ? 920 : 560);
            Assert.Equal(accept ? 1 : 0, guests);
            Assert.Equal(0, ocr.Submissions);
            if (expire) Assert.Empty(device.ExpireOnce!);
            if (accept) Assert.True(watch.CanReceiveBountyInvite, "The old activity saw the guest room before handoff.");

            async Task Feed(byte[] frame)
            {
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                guard.Recognize(stamp, frame);
                guard.Decide(stamp, touch);
                await Task.Delay(35);
            }
        }
    }

    [InviteReplay]
    public async Task HomeBetweenAcceptAndRoomDoesNotFinishTheGuestOrResetTheRoomDeadline()
    {
        var assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        long start = Qpc.Now, now = start;
        using var guest = new FamilyBoss(assets, ocr, true, _ => { }, () => now);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        Feed(Home, 0);
        Feed(Home, 3500);
        Assert.False(guest.Completion.IsCompleted);
        Feed(Room, 4000);
        Feed(Room, 34_000);
        Feed(Room, 63_990);
        Assert.False(guest.Completion.IsCompleted);
        Assert.Empty(device.Presses);
        Feed(Room, 64_000);
        Assert.True(device.Entered.Wait(500));
        Assert.Equal(new ScreenPoint(66, 45), Assert.Single(device.Presses));

        void Feed(string path, int elapsed)
        {
            using var bgr = Cv2.ImRead(Path.Combine(Root!, path));
            now = start + Qpc.Milliseconds(elapsed);
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            guest.Recognize(stamp, SimulationReplay.ToCapture(bgr));
            guest.Decide(stamp, touch);
        }
    }

    [InviteReplay]
    public async Task GuestReturnsToIdleIfTheRoomNeverOpens()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Home));
        var pixels = SimulationReplay.ToCapture(bgr);
        long start = Qpc.Now, now = start, sequence = 0;
        using var guest = new FamilyBoss(Path.Combine(Root!, "assets"), ocr, true, _ => { }, () => now);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        foreach (int elapsed in new[] { 0, 4999, 5000 })
        {
            now = start + Qpc.Milliseconds(elapsed);
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            guest.Recognize(stamp, pixels);
            guest.Decide(stamp, touch);
            Assert.Equal(elapsed == 5000, guest.Completion.IsCompletedSuccessfully);
        }
        Assert.Empty(device.Presses);
        Assert.Null(guest.WeeklyRecheckAt);
    }

    [InviteReplay(Hall)]
    public async Task GuestWaitsForRoomWithoutReadingOrOperatingTheInterruptedPage()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var hall = Cv2.ImRead(Path.Combine(Root!, Hall));
        using var home = Cv2.ImRead(Path.Combine(Root!, Home));
        using var room = Cv2.ImRead(Path.Combine(Root!, Room));
        var interrupted = SimulationReplay.ToCapture(hall);
        var transition = SimulationReplay.ToCapture(home);
        var waiting = SimulationReplay.ToCapture(room);
        foreach (bool arrives in new[] { false, true })
        {
            long start = Qpc.Now, now = start, sequence = 0;
            var log = new List<string>();
            using var guest = new FamilyBoss(Path.Combine(Root!, "assets"), ocr, true, log.Add, () => now);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            Feed(interrupted, 0);
            Feed(transition, 2500);
            Feed(interrupted, 4999);
            Assert.False(guest.Completion.IsCompleted);
            Assert.Equal(CaptureContext.Responsive, guest.CaptureMode);
            Feed(arrives ? waiting : interrupted, 5000);
            Assert.Equal(!arrives, guest.Completion.IsCompletedSuccessfully);
            Assert.Equal(!arrives, log.Any(line => line.Contains("未确认入队", StringComparison.Ordinal)));
            Assert.Equal(CaptureContext.Work, guest.CaptureMode);
            Assert.Null(guest.WeeklyRecheckAt);
            Assert.Empty(device.Presses);
            Assert.Equal(0, ocr.Submissions);

            void Feed(byte[] frame, int ms)
            {
                now = start + Qpc.Milliseconds(ms);
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                guest.Recognize(stamp, frame);
                guest.Decide(stamp, touch);
            }
        }
    }

    [InviteReplay(ReadyRoom, "assets/ready.png", "assets/prepared.png")]
    public async Task OnlyTheVerifiedGuestRoomUsesTheReadyButtonWithoutOcr()
    {
        var assets = Path.Combine(Root!, "assets");
        using var source = Cv2.ImRead(Path.Combine(Root!, ReadyRoom));
        var ready = WithButton("ready");
        var prepared = WithButton("prepared");
        var disabled = WithButton("ready", disabled: true);
        var otherRoom = WithButton("ready", eraseTitle: true);
        foreach (var scenario in new[] { "guest", "host", "other", "disabled" })
        {
            await using var ocr = new OcrQueue(simulatedDelayMs: 1);
            long start = Qpc.Now, now = start, sequence = 0;
            using var activity = new FamilyBoss(assets, ocr, scenario != "host", _ => { }, () => now);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            Feed(scenario switch { "other" => otherRoom, "disabled" => disabled, _ => ready }, 0);
            if (scenario != "guest")
            {
                Assert.False(device.Entered.Wait(100));
                if (scenario == "disabled") Assert.Equal(0, ocr.Submissions);
                continue;
            }
            Assert.True(device.Entered.Wait(500));
            Feed(ready, 200);
            Feed(prepared, 1200);
            Feed(prepared, 30_000);
            Feed(prepared, 59_999);
            Assert.Equal(new ScreenPoint(1111, 664), Assert.Single(device.Presses));
            Feed(prepared, 60_000);
            Assert.True(SpinWait.SpinUntil(() => device.DownCount == 2, 500));
            Assert.Equal(new ScreenPoint(66, 45), device.LastPoint);
            Assert.Equal(0, ocr.Submissions);

            void Feed(byte[] image, int elapsed)
            {
                now = start + Qpc.Milliseconds(elapsed);
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                activity.Recognize(stamp, image);
                activity.Decide(stamp, touch);
            }
        }

        byte[] WithButton(string name, bool disabled = false, bool eraseTitle = false)
        {
            using var image = source.Clone();
            using var button = Cv2.ImRead(Path.Combine(assets, name + ".png"));
            using var area = new Mat(image, new Rect(1111 - button.Width / 2, 664 - button.Height / 2, button.Width, button.Height));
            if (disabled)
            {
                using var gray = button.CvtColor(ColorConversionCodes.BGR2GRAY);
                Cv2.CvtColor(gray, area, ColorConversionCodes.GRAY2BGR);
            }
            else button.CopyTo(area);
            if (eraseTitle) Cv2.Rectangle(image, new Rect(99, 10, 199, 75), Scalar.Black, -1);
            return SimulationReplay.ToCapture(image);
        }
    }

    private sealed class Watch : IFramePolicy, IDisposable
    {
        public Task Done { get; } = new TaskCompletionSource().Task;
        public bool Started { get; private set; }
        public bool CanReceiveBountyInvite { get; private set; } = true;
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) => CanReceiveBountyInvite = pixels.IsEmpty;
        public void Decide(FrameStamp stamp, TouchLoop touch) => Started = true;
        public void Dispose() { }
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

    private sealed class InviteReplayAttribute : FactAttribute
    {
        public InviteReplayAttribute(params string[] additional)
        {
            if (Root is not { } root || new[] { Member, MemberRight, Friend, Home, Room,
                "assets/invite-family-boss-title.png", "assets/invite-family-label.png" }
                .Concat(additional).Any(file => !File.Exists(Path.Combine(root, file))))
                Skip = "需要本地族员、好友邀请和家族首领接管画面。";
        }
    }
}
