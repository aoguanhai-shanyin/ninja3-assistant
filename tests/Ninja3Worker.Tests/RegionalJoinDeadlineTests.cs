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
    public async Task RetriesUseConfiguredIntervalWithoutThreeTapOrFiveSecondLimit()
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Fixture));
        byte[] frame = SimulationReplay.ToCapture(bgr);
        using var dir = new TemporaryProgress();
        var statuses = new List<string>();
        long now = Qpc.Now, sequence = 0;
        using var policy = new RegionalBoss(Path.Combine(Root!, "assets"),
            new DailyProgress(dir.Path, 0, dir.Path), statuses.Add, () => now, joinInterval: 90);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Tick();
        Tick();
        Assert.True(device.Entered.Wait(600));
        await Task.Delay(45);
        now += Qpc.Milliseconds(89);
        Tick();
        await Task.Delay(45);
        Assert.Equal(1, device.DownCount);
        now += Qpc.Milliseconds(1);
        Tick();
        await Task.Delay(45);
        Assert.Equal(2, device.DownCount);
        now += Qpc.Milliseconds(6000);
        for (int i = 0; i < 5; i++)
        {
            Tick();
            await Task.Delay(45);
            now += Qpc.Milliseconds(90);
        }
        Assert.Equal(7, device.DownCount);
        Assert.DoesNotContain(statuses, message => message.Contains("组队未确认"));

        void Tick()
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            policy.Recognize(stamp, frame);
            policy.Decide(stamp, touch);
        }
    }

    [LocalReplay("tests/fixtures/evidence/2026-12-14/regional-185/room-full.jpg")]
    public async Task RoomFullKeepsTappingBeyondJoinDeadlineThenHandsOffToFreshCard()
    {
        const string folder = "tests/fixtures/evidence/2026-12-14/regional-185/";
        byte[] before = Load(folder + "card-before-full.jpg"), full = Load(folder + "room-full.jpg"),
            after = Load(folder + "card-after-full.jpg"), next = Load(Fixture);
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
            await Task.Delay(45);
        }
        Assert.DoesNotContain(statuses, message => message.Contains("组队未确认"));
        Assert.Single(statuses, IsJoin);
        Assert.True(device.DownCount > 3);

        now += Qpc.Milliseconds(500);
        Tick(after);
        Assert.Single(statuses, IsJoin);
        now += Qpc.Milliseconds(500);
        for (int i = 0; i < 4 && statuses.Count(IsJoin) < 2; i++)
        {
            now += Qpc.Milliseconds(500);
            Tick(next);
            await Task.Delay(45);
        }
        Assert.True(statuses.Count(IsJoin) == 2, string.Join(" | ", statuses));
        Assert.Equal(0, policy.Wins);

        static bool IsJoin(string message) => message.StartsWith("已点击地区首领队伍", StringComparison.Ordinal);
        static byte[] Load(string path)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, path));
            Assert.False(image.Empty(), path);
            return SimulationReplay.ToCapture(image);
        }

        void Tick(byte[] pixels)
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
        public LocalReplayAttribute(string fixture = Fixture)
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, fixture))) Skip = "需要本地地区招募实拍。";
        }
    }
}
