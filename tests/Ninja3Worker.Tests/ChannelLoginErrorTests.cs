using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class ChannelLoginErrorTests
{
    private const string Dialog = "tests/fixtures/evidence/2026-12-19/weekend-185/105330-661.png";

    [LocalReplay]
    public async Task OnlyFreshEmptyLoginResponsesCanConfirmTheChannelDialog()
    {
        using var shot = Cv2.ImRead(Path.Combine(Root!, Dialog));
        var prompt = SimulationReplay.ToCapture(shot);
        using var partial = shot.Clone();
        Cv2.Rectangle(partial, new Rect(571, 313, 27, 41), Scalar.White, -1);
        var missingCharacter = SimulationReplay.ToCapture(partial);
        using var other = shot.Clone();
        Cv2.Rectangle(other, new Rect(446, 313, 204, 41), Scalar.White, -1);
        Cv2.PutText(other, "E100", new Point(450, 344), HersheyFonts.HersheySimplex, .9, Scalar.Black, 2);
        var differentMessage = SimulationReplay.ToCapture(other);
        using var account = shot.Clone();
        using var confirm = new Mat(account, new Rect(900, 440, 71, 41));
        using var secondButton = new Mat(account, new Rect(765, 440, 71, 41));
        confirm.CopyTo(secondButton);
        var twoButtons = SimulationReplay.ToCapture(account);
        Cv2.Rectangle(shot, new Rect(897, 435, 80, 54), Scalar.White, -1);
        var missingButton = SimulationReplay.ToCapture(shot);

        string assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(assets);
        using var daily = new DailySequence(_ => { }, stayOnline: true);
        using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        Tick(prompt);
        Tick(prompt);
        Assert.Equal(1, ocr.Submissions);
        // Even one missing glyph must invalidate the prior OCR on a white dialog.
        await FeedUntil(missingCharacter, () => ocr.Submissions >= 2 || device.Entered.IsSet);
        Assert.False(device.Entered.IsSet);
        // Reject both the old OCR result on a changed frame and the new text itself.
        await FeedUntil(differentMessage, () => ocr.Submissions >= 3);
        Tick(missingButton);
        Tick(missingButton);
        Tick(twoButtons);
        Tick(twoButtons);
        Assert.False(device.Entered.Wait(100));
        Assert.Equal(3, ocr.Submissions);

        await FeedUntil(prompt, () => Volatile.Read(ref device.UpCount) == 1);
        Tick(prompt);
        Tick(new byte[FrameLoop.BufferSize]);
        Tick(prompt);
        Tick(prompt);
        var point = Assert.Single(device.Presses);
        Assert.InRange(point.X, 910, 960);
        Assert.InRange(point.Y, 447, 473);
        Assert.Equal(1, device.UpCount);

        async Task FeedUntil(byte[] pixels, Func<bool> ready)
        {
            long end = Qpc.Now + Qpc.Milliseconds(5000);
            while (!ready() && Qpc.Now < end)
            {
                Tick(pixels);
                await Task.Delay(45);
            }
            Assert.True(ready());
        }

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            guard.Recognize(stamp, pixels);
            guard.Decide(stamp, touch);
        }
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

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Dialog)) ||
                !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")))
                Skip = "需要 185 渠道登录提示和 OCR 模型。";
        }
    }
}
