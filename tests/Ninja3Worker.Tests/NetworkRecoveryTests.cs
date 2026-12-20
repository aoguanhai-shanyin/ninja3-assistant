using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class NetworkRecoveryTests
{
    private const string Screens = "tests/fixtures/evidence/2026-12-19/weekend-185/";
    private const string Home = "tests/fixtures/runtime/daily-cleanup/runs/20261122-073950-848600-pet_feed/0001-home-done.png";

    [LocalReplay]
    [InlineData("083649-523.png")]
    [InlineData("083947-355.png")]
    public async Task ReconnectWaitsForTheGameAndResumesTheOriginalTaskOnce(string file)
    {
        byte[] home = Read(Home), prompt = Read(Screens + file), loading = new byte[FrameLoop.BufferSize];
        string assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(assets);
        using var navigation = new TaskMenuNavigation(assets, ocr);
        using var daily = new DailySequence(_ => { }, navigation: navigation);
        var activity = new Probe();
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0, saved = 0;
        daily.Add("周末活动", () =>
        {
            Interlocked.Increment(ref starts);
            return new(activity, activity, result.Task, () => Interlocked.Increment(ref saved));
        });
        using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        await FeedUntil(home, () => activity.Decisions > 0);
        // A second outage at a confirmed home must not inherit the first one's retry delay.
        for (int outage = 1; outage <= 2; outage++)
        {
            int before = activity.Decisions;
            long requests = ocr.Submissions;
            Tick(prompt);
            Tick(prompt);
            Assert.True(ocr.Submissions > requests);
            await FeedUntil(prompt, () => Volatile.Read(ref device.UpCount) == outage);
            Tick(prompt);
            requests = ocr.Submissions;
            for (int i = 0; i < 3; i++) Tick(loading);
            for (int i = 0; i < 4; i++) Tick(prompt);
            Assert.Equal(before, activity.Decisions);
            Assert.Equal(requests, ocr.Submissions);
            Assert.Equal(outage, device.Presses.Count);
            Assert.False(daily.Completion.IsCompleted);
            await FeedUntil(home, () => activity.Decisions > before);
            Assert.Equal(before + 1, activity.Decisions);
            Assert.Equal(0, saved);
        }

        result.SetResult();
        await FeedUntil(home, () => daily.Completion.IsCompletedSuccessfully);
        Assert.Equal(1, starts);
        Assert.Equal(1, saved);
        Assert.Equal(2, device.UpCount);
        Assert.All(device.Presses, press =>
        {
            Assert.InRange(press.X, 605, 675);
            Assert.InRange(press.Y, 508, 550);
        });

        async Task FeedUntil(byte[] pixels, Func<bool> ready)
        {
            long end = Qpc.Now + Qpc.Milliseconds(5000);
            while (!ready() && Qpc.Now < end)
            {
                Tick(pixels);
                await Task.Delay(25);
            }
            Assert.True(ready());
        }

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            guard.Recognize(stamp, pixels);
            if (touch.IsCurrent(stamp)) guard.Decide(stamp, touch);
        }
    }

    private sealed class Probe : IFramePolicy, IDisposable
    {
        public int Decisions { get; private set; }
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) => Decisions++;
        public void Dispose() { }
    }

    private static byte[] Read(string path)
    {
        using var image = Cv2.ImRead(Path.Combine(Root!, path));
        return SimulationReplay.ToCapture(image);
    }

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalReplayAttribute : TheoryAttribute
    {
        public LocalReplayAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Home)) ||
                !File.Exists(Path.Combine(root, Screens, "083649-523.png")) ||
                !File.Exists(Path.Combine(root, Screens, "083947-355.png")) ||
                !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")))
                Skip = "需要 185 重连弹窗、主页截图和 OCR 模型。";
        }
    }
}
