using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RegionalJoinDeadlineTests
{
    [Fact]
    public async Task RepeatedTapsRenewMoveAndStopWithoutRevivingStaleFrames()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        ScreenPoint first = new(502, 557), moved = new(502, 457);
        Assert.True(touch.RepeatTap(Frame(), 3, first, 30));
        Assert.True(device.Entered.Wait(600));
        await Task.Delay(620);
        Assert.True(touch.RepeatTap(Frame(), 3, first, 30));
        await Task.Delay(500);
        int firstBurst = device.DownCount;
        await Task.Delay(120);
        Assert.True(device.DownCount > firstBurst);
        var old = Frame();
        Assert.True(touch.RepeatTap(old, 3, moved, 30));
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Contains(moved), 500));
        var stop = Frame();
        touch.StopRepeatedTaps(stop);
        Assert.False(touch.RepeatTap(old, 3, first, 30));
        Assert.False(touch.RepeatTap(stop, 3, moved, 30));
        await AssertStopped();
        Assert.All(device.Presses.SkipWhile(p => p == first), p => Assert.Equal(moved, p));

        var live = Frame();
        Assert.True(touch.RepeatTap(live, 3, first, 20));
        await touch.Pause();
        Assert.True(touch.Resume());
        Assert.False(touch.RepeatTap(live, 3, first, 20));
        await AssertStopped();
        Assert.True(touch.RepeatTap(Frame(), 3, first, 30));
        Assert.True(touch.ChangeScene(Frame()));
        await AssertStopped();

        FrameStamp Frame()
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            return stamp;
        }
        async Task AssertStopped()
        {
            await Task.Delay(40);
            int count = device.DownCount;
            await Task.Delay(110);
            Assert.Equal(count, device.DownCount);
            Assert.Equal(count, device.UpCount);
            Assert.Null(touch.Fault);
        }
    }

    [Fact]
    public async Task OnlyTheRepeatedTapBuilderMayExtendMenuTaps()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var frame));
        long now = frame.CapturedAt;
        Assert.False(touch.Submit(new(frame, now, now + Qpc.Milliseconds(1000), 3, false,
            [new(502, 557, now, now + Qpc.Milliseconds(10), now + Qpc.Milliseconds(25), true)])));
        Assert.False(touch.RepeatTap(frame, 3, new(502, 557), 19));
        Assert.False(touch.RepeatTap(frame, 3, new(502, 557), 1001));
        Assert.False(touch.RepeatTap(frame with { CapturedAt = now - Qpc.Milliseconds(201) }, 3, new(502, 557), 30));
        Assert.False(touch.RepeatTap(frame, 3, new(-1, 557), 30));
        Assert.Empty(device.Presses);
    }

    private const string Fixture = "tests/fixtures/evidence/2026-12-11/regional-152/room-failed-live.png";
    private static string? Root
    {
        get
        {
            for (var path = new DirectoryInfo(AppContext.BaseDirectory); path is not null; path = path.Parent)
                if (File.Exists(Path.Combine(path.FullName, "Ninja3Assistant.slnx"))) return path.FullName;
            return null;
        }
    }

    [LocalReplay]
    public async Task RoomFailureStopsTheCardEvenWhenTheNoticeFades()
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Fixture));
        byte[] failure = SimulationReplay.ToCapture(bgr);
        Cv2.Rectangle(bgr, new Rect(268, 234, 745, 50), Scalar.Black, -1);
        await CheckStops(SimulationReplay.ToCapture(bgr), failure);
    }

    private const string Live = "tests/fixtures/evidence/2026-12-17/regional/";

    [LocalReplay(Live + "105041497-index0.png")]
    public async Task UnknownBlackBossRoomErrorStopsTheCard()
    {
        byte[] card = Load(Live + "105149059-index0.png");
        await CheckStops(card, Load(Live + "105041497-index0.png"));
    }

    private const string Animation = "tests/fixtures/evidence/2026-12-14/regional-1730/";

    [LocalReplay(Animation + "173424-205.jpg")]
    public void AnimatedFullNoticeIsNeverMistakenForARejection()
    {
        using var reader = new GameScreenReader(Path.Combine(Root!, "assets"), bountyBoard: true, regionalChat: true);
        foreach (string file in new[] { "173424-205.jpg", "173424-206.jpg", "173424-207.jpg", "173425-208.jpg",
            "173425-209.jpg", "173427-218.jpg", "173538-548.jpg" })
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Animation + file));
            using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
            using var raw = rgba.Flip(FlipMode.X);
            var expected = file == "173425-208.jpg" ? JoinFeedback.None : JoinFeedback.RoomFull;
            Assert.Equal(expected, reader.ReadRegionalJoinFeedback(raw, bottomUp: true));
            Assert.Equal(expected, reader.ReadRegionalJoinFeedback(rgba, includeBountyFeedback: false));
        }
    }

    private static async Task CheckStops(byte[] card, byte[] feedback)
    {
        using var dir = new TemporaryProgress();
        var statuses = new List<string>();
        long now = Qpc.Now, sequence = 0;
        using var policy = new RegionalBoss(Path.Combine(Root!, "assets"),
            new DailyProgress(dir.Path, 0, dir.Path), statuses.Add, () => now, joinInterval: 150);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Tick(card);
        Tick(card);
        Assert.True(device.Entered.Wait(600));
        now += Qpc.Milliseconds(40);
        Tick(feedback);
        await Task.Delay(190);
        Assert.Equal(1, device.DownCount);
        Assert.Contains(statuses, message => message.Contains("停止尝试该条"));
        for (int i = 0; i < 7; i++)
        {
            now += Qpc.Milliseconds(1000);
            Tick(card);
            await Task.Delay(25);
        }
        Assert.Equal(1, device.DownCount);
        Assert.Equal(CaptureContext.RegionalWatch, policy.CaptureMode);
        Assert.Equal(0, policy.Wins);

        void Tick(byte[] frame)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            policy.Recognize(stamp, frame);
            policy.Decide(stamp, touch);
        }
    }

    [LocalReplay("tests/fixtures/evidence/2026-12-14/regional-185/room-full.jpg")]
    public async Task FullAndSilentFramesKeepTappingBeyondDeadlineThenSwitchOnFirstFrame()
    {
        const string folder = "tests/fixtures/evidence/2026-12-14/regional-185/";
        byte[] before = Load(folder + "card-before-full.jpg"), full = Load(folder + "room-full.jpg"),
            after = Load(folder + "card-after-full.jpg"), next = Load("tests/fixtures/experiments/2026-11-30/regional-boss-missed/live-card.png");
        using var dir = new TemporaryProgress();
        var statuses = new List<string>();
        long now = Qpc.Now, sequence = 0;
        using var policy = new RegionalBoss(Path.Combine(Root!, "assets"),
            new DailyProgress(dir.Path, 0, dir.Path), statuses.Add, () => now);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;

        Tick(before);
        Tick(before);
        Assert.Single(statuses, IsJoin);
        Assert.True(device.Entered.Wait(600));
        for (int i = 0; i < 7; i++)
        {
            now += Qpc.Milliseconds(900);
            Tick(full);
            await Task.Delay(55);
        }
        Assert.DoesNotContain(statuses, message => message.Contains("组队未确认"));
        Assert.Single(statuses, IsJoin);
        Assert.True(device.DownCount > 3);

        int attempts = device.DownCount;
        now += Qpc.Milliseconds(500);
        Tick(after);
        await Task.Delay(120);
        Assert.True(device.DownCount > attempts);
        Assert.Single(statuses, IsJoin);
        now += Qpc.Milliseconds(500);
        Tick(next);
        Assert.True(statuses.Count(IsJoin) == 2, string.Join(" | ", statuses));
        Assert.Equal(0, policy.Wins);

        static bool IsJoin(string message) => message.StartsWith("正在抢地区首领队伍", StringComparison.Ordinal);
        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            policy.Recognize(stamp, pixels);
            policy.Decide(stamp, touch);
        }
    }

    private static byte[] Load(string path)
    {
        using var image = Cv2.ImRead(Path.Combine(Root!, path));
        Assert.False(image.Empty(), path);
        return SimulationReplay.ToCapture(image);
    }

    private sealed class TemporaryProgress : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ninja3-regional-timeout-");
        internal string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute(string fixture = Fixture)
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, fixture))) Skip = "需要本地地区招募实拍。";
        }
    }
}
