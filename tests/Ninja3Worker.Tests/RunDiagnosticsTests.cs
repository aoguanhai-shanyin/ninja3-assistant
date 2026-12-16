using System.IO.Compression;
using System.Text.Json;
using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RunDiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("n3-diagnostics-");
    private static string Root
    {
        get
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
                root = root.Parent ?? throw new DirectoryNotFoundException();
            return root.FullName;
        }
    }

    [Fact]
    public void SlowWorkIsDistributedAndFightsAreUnaffected()
    {
        Assert.False(new FrameBudget(2, 2, 1).IsValid);
        Assert.False(new FrameBudget(0, 1, 2).IsValid);
        var busy = new FrameBudget(1, 3, 1);
        Assert.Equal(15, busy.Limit(60, CaptureContext.Work));
        Assert.Equal(1, busy.Limit(1, CaptureContext.Work));
        Assert.Equal(60, busy.Limit(60, CaptureContext.Combat));
        Assert.Equal(60, busy.Limit(60, CaptureContext.Responsive));
        Assert.Equal(20, busy.Limit(20, CaptureContext.RegionalWatch));
        Assert.Equal(60, FrameBudget.Solo.Limit(60, CaptureContext.Work));
        long[] slots = [.. Enumerable.Range(0, 3).Select(slot => new FrameBudget(slot, 3, 0).Align(31, 900))];
        Assert.Equal(3, slots.Distinct().Count());
        Assert.All(slots, tick => Assert.InRange(tick, 31, 930));
    }

    [Fact]
    public async Task LiveLoopAppliesAndReleasesShareWithoutChangingBaseConfiguration()
    {
        using var policy = new SimulatedFrames(0);
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        using var frames = new FrameLoop(policy, policy, touch, new CaptureRates(40, 20, 60));
        frames.SetBudget(new(0, 3, 1));
        Assert.Equal(15, frames.TargetCaptureRate);
        frames.SetBudget(new(5, 1, 0));
        Assert.Equal(15, frames.TargetCaptureRate);
        var current = ProtocolJson.ToElement(frames.Metrics(live: true)).GetProperty("live");
        Assert.Equal(3, current.GetProperty("count").GetInt32());
        Assert.Equal("work", current.GetProperty("context").GetString());
        Assert.True(current.GetProperty("memoryMiB").GetInt64() > 0);
        frames.SetBudget(FrameBudget.Solo);
        Assert.Equal(40, frames.TargetCaptureRate);
    }

    [Fact]
    public async Task InterruptedCaptureOutlastsEightSecondsAndIgnoresFlickeringFrames()
    {
        var source = new InterruptedCapture();
        var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var diagnostics = new RunDiagnostics(scratch.FullName, scratch.FullName, messages.Enqueue);
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var old));
        using var frames = new FrameLoop(source, source, touch, diagnostics: diagnostics);
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(8350);
        Assert.False(touch.IsCurrent(old));
        Assert.Null(frames.Fault);
        Assert.False(source.FirstDecision.Task.IsCompleted);
        Assert.InRange(Volatile.Read(ref source.Failures), 1, 32);
        Volatile.Write(ref source.Restore, true);
        int first = await source.FirstDecision.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, first);
        Assert.Null(frames.Fault);
        Assert.Single(messages, text => text.StartsWith("自动恢复 · MuMu", StringComparison.Ordinal));
        Assert.Single(messages, text => text.StartsWith("恢复成功 · MuMu", StringComparison.Ordinal));
    }

    private sealed class InterruptedCapture : IFrameSource, IFramePolicy
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<int> FirstDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Failures;
        public bool Restore;
        private int restored, observed;

        public void Capture(Span<byte> pixels)
        {
            Started.TrySetResult();
            if (!Volatile.Read(ref Restore) || ++restored == 2)
            {
                Interlocked.Increment(ref Failures);
                throw new FrameCaptureUnavailableException("MuMu 截图失败，状态 4，尺寸 1280×720。");
            }
            pixels[0] = (byte)restored;
        }

        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) => observed = pixels[0];
        public bool IsGameDisplay() => restored != 3;
        public void Decide(FrameStamp stamp, TouchLoop touch) => FirstDecision.TrySetResult(observed);
    }

    [Fact]
    public void CleanupOnlyDeletesOwnedCasesOldestFirstAndEnforcesBothLimits()
    {
        string Create(int day)
        {
            string file = Path.Combine(scratch.FullName, $"incident-202612{day:D2}-123456000-{Guid.NewGuid():N}.n3case");
            File.WriteAllBytes(file, new byte[15]);
            return file;
        }
        var first = Create(1);
        var second = Create(2);
        var third = Create(3);
        var other = Path.Combine(scratch.FullName, "incident-personal.n3case");
        File.WriteAllText(other, "unrelated");
        RunDiagnostics.Trim(scratch.FullName, keep: 2);
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        RunDiagnostics.Trim(scratch.FullName, bytes: 20);
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(third));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task NormalNavigationDoesNotWriteAndDiagnosticFailuresCannotStopTheWorker()
    {
        List<string> messages = [];
        await using (var diagnostics = new RunDiagnostics(scratch.FullName, scratch.FullName, messages.Add))
        {
            var data = new byte[FrameLoop.BufferSize];
            diagnostics.Status("正在检查邮件。");
            diagnostics.Observe(new(1, 1, Qpc.Now), data, () => throw new InvalidOperationException("No metrics on normal path"));
            Assert.Empty(scratch.GetFiles());
            var invalid = Path.Combine(scratch.FullName, "file");
            File.WriteAllText(invalid, "unchanged");
            await using var failing = new RunDiagnostics(invalid, scratch.FullName, messages.Add);
            failing.Status("邮件 · 未找到入口 · 保留进度，稍后重试");
            failing.Observe(new(2, 1, Qpc.Now), data, () => new { captured = 2 });
        }
        Assert.Contains("保存失败", Assert.Single(messages));
        Assert.Equal("unchanged", File.ReadAllText(Path.Combine(scratch.FullName, "file")));
    }

    [Fact]
    public void EveryReplayProfileCanClassifyLoadingFramesAndRejectTampering()
    {
        string assets = Path.Combine(Root, "assets");
        if (!File.Exists(Path.Combine(assets, "warm-snow", "home-entry.png"))) return;
        var loading = new IncidentReplay.Image("trigger.png", new(1, 1, Qpc.Now), new byte[FrameLoop.BufferSize]);
        foreach (string label in new[] { "忍阶奖励", "地区首领", "家族首领", "悬赏商店", "邮件奖励", "雪落忍界单人探索", "雪落忍界多人日常", "A级悬赏" })
        {
            var profile = IncidentReplay.Profile(label);
            var path = Path.Combine(scratch.FullName, profile + ".n3case");
            using (var stream = File.Create(path))
                IncidentReplay.Write(stream, assets, profile, label, [loading]);
            Assert.True(IncidentReplay.Check(path, assets).Passed, label);
            Assert.False(IncidentReplay.Check(path, assets, "Portal").Passed, label);
        }
        Assert.Equal(8, scratch.GetFiles("*.n3case").Length);
    }

    [Fact]
    public async Task RedPortalGeneratesPlayableCaseWithoutLiveInput()
    {
        var file = Path.Combine(Root, "tests/fixtures/warm-snow/boss-portal-144608221.png");
        if (!File.Exists(file)) return;
        var assets = Path.Combine(Root, "assets");
        using var image = Cv2.ImRead(file);
        var pixels = SimulationReplay.ToCapture(image);
        long now = Qpc.Now;
        List<string> events = [];
        await using (var diagnostics = new RunDiagnostics(scratch.FullName, assets, events.Add)
        {
            Context = () => ("雪落忍界单人探索", this, null)
        })
        {
            var old = new FrameStamp(1, 2, now);
            diagnostics.Observe(old, pixels, () => new { });
            diagnostics.Pressed(old, 3, new(753, 366, now, now, now, true), now);
            diagnostics.Status("自动恢复 · 雪落忍界 · 复查");
            diagnostics.Observe(new(2, 2, now + Qpc.Milliseconds(100)), pixels, () => JsonElement.Parse("""{"recognized":2}"""));
            diagnostics.Status("恢复成功 · 雪落忍界 · 已进入传送门");
            diagnostics.Observe(new(3, 2, now + Qpc.Milliseconds(500)), pixels, () => new { });
            diagnostics.Status("恢复失败 · 雪落忍界 · 重复异常");
            diagnostics.Observe(new(4, 2, now + Qpc.Milliseconds(900)), pixels, () => new { });
            var metrics = ProtocolJson.ToElement(diagnostics.Metrics());
            Assert.Equal(1, metrics.GetProperty("suppressed").GetInt32());
            Assert.Equal(1, metrics.GetProperty("recoveries").GetInt32());
        }
        Assert.Contains("已保存", Assert.Single(events));
        var path = Assert.Single(scratch.GetFiles("*.n3case")).FullName;
        using (var zip = ZipFile.OpenRead(path))
        {
            using var json = JsonDocument.Parse(zip.GetEntry("case.json")!.Open());
            var trace = json.RootElement.GetProperty("evidence").GetProperty("trigger");
            Assert.Equal(753, trace.GetProperty("touches")[0].GetProperty("x").GetInt32());
            Assert.Equal(2, trace.GetProperty("metrics").GetProperty("recognized").GetInt32());
            Assert.Equal(4, zip.Entries.Count);
        }
        var result = IncidentReplay.Check(path, assets);
        Assert.True(result.Passed);
        Assert.Equal("Portal", result.Frames[1].Actual.Scene);
        Assert.False(IncidentReplay.Check(path, assets, "SafeRoom").Passed);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            using var stream = zip.GetEntry("trigger.png")!.Open();
            stream.WriteByte(1);
        }
        Assert.Throws<InvalidDataException>(() => IncidentReplay.Check(path, assets));
    }

    public void Dispose() => scratch.Delete(recursive: true);
}
