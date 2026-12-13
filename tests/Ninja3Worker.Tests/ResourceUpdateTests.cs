using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class ResourceUpdateTests
{
    private const string Recording = "tests/fixtures/evidence/2026-12-03/client-update/resource-download.png";
    private const string Home = "tests/fixtures/runtime/daily-cleanup/runs/20261122-073950-848600-pet_feed/0001-home-done.png";
    private const string Restart = "tests/fixtures/evidence/2026-12-03/client-update/restart-client-synthetic.png";

    [LocalUpdateReplay(needsHome: true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshUpdateFramesConfirmOnceAndResumeAtHome(bool changedSize)
    {
        using var screenshot = Cv2.ImRead(Path.Combine(Root!, Recording));
        if (changedSize)
        {
            Cv2.Rectangle(screenshot, new Rect(302, 163, 46, 21), new Scalar(28, 13, 7), -1);
            Cv2.PutText(screenshot, "42MB", new Point(302, 180), HersheyFonts.HersheySimplex, .43, Scalar.White);
        }
        var prompt = Capture(screenshot);
        using var home = Cv2.ImRead(Path.Combine(Root!, Home));
        var homePixels = SimulationReplay.ToCapture(home);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var downstream = new BackgroundTask();
        using var policy = new PresetConfirmation(ocr, downstream, systemAssets: Path.Combine(Root!, "assets"));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;

        Frame(prompt);
        Assert.Equal(0, downstream.Decisions);
        Assert.False(device.Entered.Wait(100));
        Frame(prompt);
        Assert.True(device.Entered.Wait(1500), "The confirmed download never received a tap.");
        var point = Assert.Single(device.Presses);
        Assert.InRange(point.X, 705, 888);
        Assert.InRange(point.Y, 487, 537);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 1, 1500));
        Frame(prompt);
        Frame(prompt);
        Frame(new byte[FrameLoop.BufferSize]); // The client is still loading.
        Assert.Equal(0, downstream.Decisions);
        await Task.Delay(300);
        Frame(homePixels);
        Frame(homePixels);
        Assert.True(downstream.Decisions > 0);
        Assert.Single(device.Presses);
        Assert.Equal(0, ocr.Submissions);

        void Frame(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            policy.Recognize(stamp, pixels);
            policy.Decide(stamp, touch);
        }
    }

    [LocalUpdateReplay]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptThatLosesItsUpdateTextOrConfirmButtonNeverTaps(bool removeButton)
    {
        using var screenshot = Cv2.ImRead(Path.Combine(Root!, Recording));
        var prompt = Capture(screenshot);
        var area = removeButton ? new Rect(337, 222, 108, 35) : new Rect(242, 120, 144, 66);
        Cv2.Rectangle(screenshot, area, new Scalar(28, 13, 7), -1);
        var other = Capture(screenshot);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var policy = new PresetConfirmation(ocr, new BackgroundTask(), systemAssets: Path.Combine(Root!, "assets"));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        foreach (var pixels in new[] { prompt, other, other, other })
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            policy.Recognize(stamp, pixels);
            policy.Decide(stamp, touch);
        }
        Assert.False(device.Entered.Wait(150));
        Assert.Equal(0, ocr.Submissions);
    }

    private static byte[] Capture(Mat screenshot)
    {
        using var resized = screenshot.Resize(new Size(FrameLoop.Width, FrameLoop.Height));
        return SimulationReplay.ToCapture(resized);
    }

    [LocalRestartReplay]
    public async Task RestartConfirmationThenResourceDownloadTapTheirOwnButtons()
    {
        var assets = Path.Combine(Root!, "assets");
        using var restart = Cv2.ImRead(Path.Combine(Root!, Restart));
        using var download = Cv2.ImRead(Path.Combine(Root!, Recording));
        var restartPixels = SimulationReplay.ToCapture(restart);
        var downloadPixels = Capture(download);
        await using var ocr = new OcrQueue(assets);
        var downstream = new BackgroundTask();
        using var guard = new PresetConfirmation(ocr, downstream, systemAssets: assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        await UntilTap(restartPixels, 1);
        Assert.True(ocr.Submissions > 0);
        long restartRequests = ocr.Submissions;
        await UntilTap(downloadPixels, 2);
        Assert.Equal(restartRequests, ocr.Submissions);
        Assert.Equal(0, downstream.Decisions);
        Assert.Collection(device.Presses,
            point => { Assert.InRange(point.X, 570, 710); Assert.InRange(point.Y, 493, 547); },
            point => { Assert.InRange(point.X, 705, 888); Assert.InRange(point.Y, 487, 537); });

        async Task UntilTap(byte[] pixels, int expected)
        {
            for (int frame = 0; frame < 125 && device.Presses.Count < expected; frame++)
            {
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                guard.Recognize(stamp, pixels);
                guard.Decide(stamp, touch);
                await Task.Delay(40);
            }
            Assert.Equal(expected, device.Presses.Count);
        }
    }

    [LiveRestartReplay]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealRestartUsesVisualEvidenceAndOnlyRelaunchesIfItStays(bool stuck)
    {
        using var prompt = Cv2.ImRead(Path.Combine(Root!, "tests/fixtures/evidence/2026-12-10/season-update/restart-185.png"));
        using var download = Cv2.ImRead(Path.Combine(Root!, "tests/fixtures/evidence/2026-12-10/season-update/download-185.png"));
        byte[] restart = Capture(prompt), next = Capture(download);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var downstream = new BackgroundTask();
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        int relaunched = 0;
        using var guard = new PresetConfirmation(ocr, downstream, systemAssets: Path.Combine(Root!, "assets"),
            restartGame: () => { relaunched++; return Task.CompletedTask; }, restartGraceMs: 200);
        await touch.Initialized;
        long sequence = 0;
        Frame(restart);
        Frame(restart);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 1, 1500));
        Frame(restart);
        if (!stuck)
        {
            Frame(next);
            Frame(next);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 2, 1500));
        }
        await Task.Delay(300);
        for (int i = 0; i < 4; i++) Frame(stuck ? restart : next);
        Assert.Equal(stuck ? 1 : 0, relaunched);
        Assert.Equal(stuck ? 1 : 2, device.Presses.Count);
        Assert.Equal(0, ocr.Submissions);
        Assert.Equal(0, downstream.Decisions);
        var button = device.Presses.First();
        Assert.InRange(button.X, 600, 670);
        Assert.InRange(button.Y, 505, 535);

        void Frame(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            guard.Recognize(stamp, pixels);
            guard.Decide(stamp, touch);
        }
    }

    private sealed class LiveRestartReplayAttribute : TheoryAttribute
    {
        public LiveRestartReplayAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, "tests/fixtures/evidence/2026-12-10/season-update/restart-185.png")) ||
                !File.Exists(Path.Combine(root, "tests/fixtures/evidence/2026-12-10/season-update/download-185.png")))
                Skip = "需要 185 的重启和下载实机画面。";
        }
    }

    private sealed class BackgroundTask : IFramePolicy
    {
        public int Decisions { get; private set; }
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) => Decisions++;
    }

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker", "Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalUpdateReplayAttribute : TheoryAttribute
    {
        public LocalUpdateReplayAttribute(bool needsHome = false)
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Recording)) ||
                needsHome && !File.Exists(Path.Combine(root, Home)))
                Skip = "需要本地资源更新弹窗和主页回放截图。";
        }
    }

    private sealed class LocalRestartReplayAttribute : FactAttribute
    {
        public LocalRestartReplayAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Restart)) ||
                !File.Exists(Path.Combine(root, Recording)) || !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")))
                Skip = "需要本地重启模拟图、资源下载截图和 OCR 模型。";
        }
    }
}
