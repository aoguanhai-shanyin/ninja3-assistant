using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RegionalJoinDeadlineTests
{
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
    public async Task UnreadableFailureToastCannotKeepSendingJoinActionsForever()
    {
        string assets = Path.Combine(Root!, "assets");
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Fixture));
        byte[] frame = SimulationReplay.ToCapture(bgr);
        using var dir = new TemporaryProgress();
        var statuses = new List<string>();
        long now = Qpc.Now;
        using var policy = new RegionalBoss(assets, new DailyProgress(dir.Path, 0, dir.Path), statuses.Add, () => now);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        Tick();
        Tick();
        Assert.True(device.Entered.Wait(600));
        Assert.InRange(device.LastPoint.X, 420, 590);
        Assert.InRange(device.LastPoint.Y, 430, 475);
        now += Qpc.Milliseconds(5001);
        Tick();
        Assert.Contains(statuses, s => s.Contains("组队未确认"));
        await Task.Delay(40);
        int taps = device.DownCount;
        for (int i = 0; i < 8; i++)
        {
            now += Qpc.Milliseconds(500);
            Tick();
            await Task.Delay(25);
        }
        Assert.Equal(taps, device.DownCount);
        Assert.Equal(0, policy.Wins);

        void Tick()
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            policy.Recognize(stamp, frame);
            policy.Decide(stamp, touch);
        }
    }

    [LocalReplay]
    public async Task RecruitmentRetriesStayBoundedAtTheFastDefaultInterval()
    {
        string assets = Path.Combine(Root!, "assets");
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Fixture));
        byte[] pixels = SimulationReplay.ToCapture(bgr);
        using var dir = new TemporaryProgress();
        var statuses = new List<string>();
        long now = Qpc.Now, sequence = 0;
        using var policy = new RegionalBoss(assets, new DailyProgress(dir.Path, 0, dir.Path), statuses.Add,
            () => now, joinInterval: 30);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;

        Tick();
        Tick();
        Assert.True(device.Entered.Wait(600));
        for (int i = 0; i < 12; i++)
        {
            now += Qpc.Milliseconds(30);
            Tick();
            await Task.Delay(24);
        }
        Assert.Equal(2, device.DownCount);
        for (int i = 0; i < 8; i++)
        {
            now += Qpc.Milliseconds(100);
            Tick();
            await Task.Delay(24);
        }
        Assert.Equal(3, device.DownCount);
        Assert.Single(statuses, s => s.StartsWith("已点击地区首领队伍", StringComparison.Ordinal));
        now += Qpc.Milliseconds(5000);
        Tick();
        Assert.Contains(statuses, s => s.Contains("组队未确认"));

        void Tick()
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            policy.Recognize(stamp, pixels);
            policy.Decide(stamp, touch);
        }
    }

    private sealed class TemporaryProgress : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ninja3-regional-timeout-");
        internal string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Fixture))) Skip = "需要本地 152 招募失败实拍。";
        }
    }
}
