using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class NetworkRecoveryTests
{
    private const string Screens = "tests/fixtures/evidence/2026-12-19/weekend-185/";
    private const string TimeoutPrompt = "tests/fixtures/runtime/reconnect-152-20261223/initial.png";
    private const string Home = "tests/fixtures/runtime/daily-cleanup/runs/20261122-073950-848600-pet_feed/0001-home-done.png";

    [Theory]
    [InlineData("与服务器通信超时", "点击重新连接", "确定", true)]
    [InlineData("与服务器通信发生网络错误", "点击重新连接", "确定", true)]
    [InlineData("与服务器通信超时", "点击返回登录界面", "确定", false)]
    [InlineData("与服务器通信超时", "点击重新连接", "取消", false)]
    [InlineData("与服务器通信超时，请稍后重试", "点击重新连接", "确定", false)]
    public void ReconnectRequiresTheReasonInstructionAndButton(string reason, string instruction, string button, bool valid)
    {
        OcrQueue.Word[] words =
        [
            new("网络错误", 580, 268, 120, 28), new(reason, 540, 329, 200, 24),
            new(instruction, 565, 388, 150, 24), new(button, 607, 515, 66, 30)
        ];
        var point = LoginPage.NetworkButton((pattern, area) =>
            OcrLabels.Find(words, pattern, area) is [var hit] ? hit : null);
        Assert.Equal(valid ? new ScreenPoint(640, 530) : (ScreenPoint?)null, point);
    }

    [LocalReplay(timeout: true)]
    [InlineData(TimeoutPrompt)]
    public Task TimeoutResumesTheOriginalTask(string file) => ReplayRecovery(file);

    [LocalReplay(timeout: true)]
    [InlineData(TimeoutPrompt)]
    public async Task DisabledReconnectBlocksBackgroundTapsUntilManuallyCleared(string file)
    {
        byte[] prompt = Read(file), home = Read(Home);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var activity = new Probe();
        var messages = new List<string>();
        using var guard = new PresetConfirmation(ocr, activity, status: messages.Add, autoReconnect: false);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        for (int i = 0; i < 5; i++) Tick(prompt);
        Assert.Equal(0, activity.Decisions);
        Assert.Contains("等待手动", Assert.Single(messages));
        Assert.Equal(0, ocr.Submissions);
        Tick(home);
        Tick(home);
        Assert.Equal(1, activity.Decisions);
        Assert.Empty(device.Presses);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            guard.Recognize(stamp, pixels);
            guard.Decide(stamp, touch);
        }
    }

    [LocalReplay]
    [InlineData("083649-523.png")]
    [InlineData("083947-355.png")]
    public Task ReconnectWaitsForTheGameAndResumesTheOriginalTaskOnce(string file) => ReplayRecovery(Screens + file);

    private static async Task ReplayRecovery(string file)
    {
        byte[] home = Read(Home), prompt = Read(file), loading = new byte[FrameLoop.BufferSize];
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
        public LocalReplayAttribute(bool timeout = false)
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Home)) ||
                (timeout ? !File.Exists(Path.Combine(root, TimeoutPrompt)) :
                    !File.Exists(Path.Combine(root, Screens, "083649-523.png")) ||
                    !File.Exists(Path.Combine(root, Screens, "083947-355.png"))) ||
                !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")))
                Skip = $"需要 {(timeout ? "152" : "185")} 重连弹窗、主页截图和 OCR 模型。";
        }
    }
}
