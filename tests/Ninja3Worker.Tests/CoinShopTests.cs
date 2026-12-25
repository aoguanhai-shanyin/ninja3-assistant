using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class CoinShopTests
{
    [Theory]
    [InlineData(640, 665)]
    [InlineData(667, 538)]
    public void PriceChecksOnlyTheDigitsOnTheCoinButton(int x, int y)
    {
        using var rgba = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(250, 204, 60, 255));
        var buy = new ScreenPoint(x, y);
        var red = new Scalar(240, 63, 65, 255);
        Cv2.Rectangle(rgba, new Rect(x - 64, y - 72, 55, 24), red, -1);
        var digits = new Rect(x - 56, y - 10, 54, 20);
        Cv2.Rectangle(rgba, digits, new Scalar(61, 42, 15, 255), -1);
        Assert.False(CoinShop.RedPrice(rgba, buy));
        Cv2.Rectangle(rgba, digits, red, -1);
        Assert.True(CoinShop.RedPrice(rgba, buy));
    }

    [LocalShop]
    public void InsufficientDialogRequiresTheCoinAndAcquisitionRoute()
    {
        using var image = Load("insufficient");
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        Assert.True(CoinShop.InsufficientDialog(rgba));
        foreach (var area in new[] { new Rect(564, 101, 130, 34), new Rect(560, 156, 140, 140), new Rect(705, 409, 110, 42) })
        {
            using var masked = rgba.Clone();
            Cv2.Rectangle(masked, area, Scalar.Black, -1);
            Assert.False(CoinShop.InsufficientDialog(masked));
        }
    }

    [LocalShop]
    public Task SkipsTwoRedBookletsAndOnlyBuysTheHammer() =>
        Replay(["shelf", "expensive", "shelf", "booklet-c", "shelf", "hammer", "reward", "sold"],
            [new(846, 240), new(1100, 90), new(135, 510), new(1100, 90), new(610, 510), new(667, 538), new(637, 646)],
            "每日商店 · 忍币不足，今日跳过 2 件商品。");

    [LocalShop]
    public Task RejectionAfterConfirmationClosesTheModalAndSkipsTheLastSlot() =>
        // Reuse the real insufficient balance dialog in place of the hammer reward.
        Replay(["shelf", "expensive", "shelf", "booklet-c", "shelf", "hammer", "insufficient", "shelf"],
            [new(846, 240), new(1100, 90), new(135, 510), new(1100, 90), new(610, 510), new(667, 538), new(1100, 90)],
            "每日商店 · 忍币不足，今日跳过 3 件商品。");

    private static async Task Replay(string[] names, ScreenPoint[] expected, string message)
    {
        var device = new MockTouch { ExpireOnce = [new(667, 538)] };
        var messages = new List<string>();
        await using var ocr = new OcrQueue(Assets);
        using var policy = new CoinShop(Assets, ocr, bounty: false, messages.Add);
        using var touch = new TouchLoop(device);
        var frames = new Pages(names.Select(name =>
        {
            using var image = Load(name);
            return SimulationReplay.ToCapture(image);
        }).ToArray(), device);
        using var loop = new FrameLoop(frames, policy, touch);
        long end = Qpc.Now + Qpc.Milliseconds(24000);
        while (!policy.Completion.IsCompleted && loop.Fault is null && Qpc.Now < end)
        {
            var presses = device.Presses.ToArray();
            Assert.Equal(expected.Take(presses.Length), presses);
            await Task.Delay(25);
        }
        Assert.Null(loop.Fault);
        Assert.Empty(device.ExpireOnce!);
        Assert.Equal(expected, device.Presses);
        await policy.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(message, Assert.Single(messages));
    }

    [LocalShop]
    public async Task NeverBuysIfCheckoutLostTheNinjaCoin()
    {
        using var card = Load("shelf");
        using var checkout = Load("expensive");
        Cv2.Rectangle(checkout, new Rect(515, 642, 155, 47), Scalar.Black, -1);
        var device = new MockTouch();
        await using var ocr = new OcrQueue(Assets);
        using var policy = new CoinShop(Assets, ocr, bounty: false);
        using var touch = new TouchLoop(device);
        var frames = new Pages([SimulationReplay.ToCapture(card), SimulationReplay.ToCapture(checkout)], device);
        using var loop = new FrameLoop(frames, policy, touch);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            policy.Completion.WaitAsync(TimeSpan.FromSeconds(12)));
        Assert.Contains("购买按钮未显示忍币", error.Message);
        Assert.Equal(new[] { new ScreenPoint(846, 240) }, device.Presses);
    }

    private sealed class Pages(byte[][] frames, MockTouch device) : IFrameSource
    {
        public void Capture(Span<byte> pixels) =>
            frames[Math.Min(Volatile.Read(ref device.UpCount), frames.Length - 1)].AsSpan().CopyTo(pixels);
    }

    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Frames, name + ".png"));

    private static string Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return "";
        }
    }

    private static string Assets => Path.Combine(Root, "assets");
    private static string Frames => Path.Combine(Root, "tests/fixtures/evidence/2026-12-24/coin-shop");

    private sealed class LocalShopAttribute : FactAttribute
    {
        public LocalShopAttribute()
        {
            if (!File.Exists(Path.Combine(Assets, "daily-cleanup/coin-buy.png")) ||
                !File.Exists(Path.Combine(Assets, "ocr/ppocrv6-small/rec.onnx")) ||
                new[] { "shelf", "expensive", "booklet-c", "insufficient", "hammer", "reward", "sold" }
                    .Any(name => !File.Exists(Path.Combine(Frames, name + ".png"))))
                Skip = "需要 152 每日商店实拍、模板与 OCR 模型。";
        }
    }
}
