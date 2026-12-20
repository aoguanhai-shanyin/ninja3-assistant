using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class NetworkLateReceiptTests
{
    private const string Network = "tests/fixtures/evidence/2026-12-19/weekend-185/";
    private const string Update = "tests/fixtures/evidence/2026-12-10/season-update/";

    [LocalReplay]
    [InlineData("105330-661.png", "restart-185.png")]
    [InlineData("083947-355.png", "download-185.png")]
    public async Task LateNetworkReceiptDoesNotSuppressTheNextUpdate(string networkFile, string updateFile)
    {
        var network = Capture(Network + networkFile);
        var update = Capture(Update + updateFile);
        string assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(assets);
        using var daily = new DailySequence(_ => { }, stayOnline: true);
        using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets);
        using var release = new ManualResetEventSlim(false);
        var device = new MockTouch { Block = release };
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        try
        {
            long end = Qpc.Now + Qpc.Milliseconds(5000);
            while (!device.Entered.IsSet && Qpc.Now < end)
            {
                Tick(network);
                await Task.Delay(25);
            }
            Assert.True(device.Entered.IsSet, "The network tap never reached the SDK.");
            // The SDK has claimed the tap, but the update is already visible before TryDown returns.
            Tick(update);
            Tick(update);
            Assert.Single(device.Presses);
            Assert.Equal(0, device.UpCount);
        }
        finally
        {
            release.Set();
        }

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 1, 1500));
        Tick(update);
        Tick(update);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 2, 1500),
            "The update button never received its own tap after the late network receipt.");
        Tick(update);
        Tick(update);
        Assert.Collection(device.Presses,
            point =>
            {
                bool channel = networkFile == "105330-661.png";
                Assert.InRange(point.X, channel ? 910 : 605, channel ? 960 : 675);
                Assert.InRange(point.Y, channel ? 447 : 508, channel ? 473 : 550);
            },
            point =>
            {
                bool restart = updateFile == "restart-185.png";
                Assert.InRange(point.X, restart ? 600 : 705, restart ? 670 : 888);
                Assert.InRange(point.Y, 487, 537);
            });

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            guard.Recognize(stamp, pixels);
            guard.Decide(stamp, touch);
        }
    }

    private static byte[] Capture(string path)
    {
        using var image = Cv2.ImRead(Path.Combine(Root!, path));
        using var resized = image.Resize(new Size(FrameLoop.Width, FrameLoop.Height));
        return SimulationReplay.ToCapture(resized);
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
            if (Root is not { } root || !File.Exists(Path.Combine(root, Network, "105330-661.png")) ||
                !File.Exists(Path.Combine(root, Network, "083947-355.png")) ||
                !File.Exists(Path.Combine(root, Update, "restart-185.png")) ||
                !File.Exists(Path.Combine(root, Update, "download-185.png")) ||
                !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")))
                Skip = "需要 185 的网络提示、更新截图及 OCR 模型。";
        }
    }
}
