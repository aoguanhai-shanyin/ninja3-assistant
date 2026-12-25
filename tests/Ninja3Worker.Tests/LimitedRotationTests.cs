using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class LimitedRotationTests
{
    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private static string Assets => Path.Combine(Root!, "assets");
    private static string Frames => Path.Combine(Root!, "tests/fixtures/runtime/signin-20261224");
    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Frames, name + ".png"));
    private sealed class LocalAttribute : FactAttribute
    {
        public LocalAttribute()
        {
            if (Root is null || !File.Exists(Path.Combine(Assets, "daily-cleanup/winter-signin-title.png")) ||
                new[] { "entry152", "entry185", "gift152", "marked", "claimed152", "summon", "summon2",
                    "weapon3", "oldfull", "home", "sweep-152-12", "sweep-185-2", "sweep-185-8",
                    "sweep-185-10" }.Any(f => !File.Exists(Path.Combine(Frames, f + ".png"))))
                Skip = "需要本地两期重叠的十日签到实拍。";
        }
    }

    [Local]
    public void CardOrderAndTitleAreRequiredEvenIfGoldIsVisible()
    {
        using var reader = new GameScreenReader(Assets, limited: true);
        foreach (string name in new[] { "entry152", "entry185", "marked", "oldfull" })
        {
            using var bgr = Load(name);
            Assert.Equal(GameScene.TenDaySignIn, reader.ReadBgr(new(1, 1, 0), bgr).Scene);
            using var image = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            Assert.True(reader.ReadWinterSignIn(image, out var day), name);
            Assert.Equal(name.StartsWith("entry", StringComparison.Ordinal) ? new ScreenPoint(247, 391) : (ScreenPoint?)null, day);
            Cv2.Rectangle(image, new Rect(150, 45, 500, 105), Scalar.Black, -1);
            Assert.False(reader.ReadWinterSignIn(image, out _));
        }
        using var pending = Load("entry152");
        using var gold = pending.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var done = Load("marked");
        using var marked = done.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var one = gold[new Rect(174, 301, 173, 167)];
        using var other = gold[new Rect(364, 301, 173, 167)];
        one.CopyTo(other);
        Assert.False(reader.ReadWinterSignIn(gold, out _));
        using var second = marked[new Rect(364, 301, 173, 167)];
        one.CopyTo(second);
        Assert.True(reader.ReadWinterSignIn(marked, out var next));
        Assert.Equal(new ScreenPoint(443, 391), next);
        Cv2.Rectangle(marked, new Rect(305, 430, 51, 52), Scalar.Black, -1);
        Assert.False(reader.ReadWinterSignIn(marked, out _));
        using var gift = Load("gift152");
        using var reward = gift.CvtColor(ColorConversionCodes.BGR2RGBA);
        Assert.NotNull(reader.ReadWinterGift(reward));
        Cv2.Rectangle(reward, new Rect(690, 420, 68, 45), Scalar.Black, -1);
        Assert.Null(reader.ReadWinterGift(reward));
    }

    [Local]
    public void EachRemainingDayUsesTheGoldCardEvenWhenTheLowerRowIsClipped()
    {
        // Only day one is a live claim. Reuse its states to exercise the
        // other nine slots and crop row two at the actual viewport edge.
        using var reader = new GameScreenReader(Assets, limited: true);
        using var start = Load("entry152");
        using var after = Load("marked");
        using var gold = start.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var tick = after.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var page = tick.Clone();
        int[] left = [174, 364, 554, 745, 935];
        for (int i = 1; i < 10; i++)
        {
            int top = i < 5 ? 301 : 492;
            int height = Math.Min(182, 648 - top);
            using var target = page[new Rect(left[i % 5], top, 184, height)];
            using var available = gold[new Rect(174, 301, 184, height)];
            using var claimed = tick[new Rect(174, 301, 184, height)];
            available.CopyTo(target);
            Assert.True(reader.ReadWinterSignIn(page, out var day), $"Available day {i + 1}");
            Assert.Equal(new ScreenPoint(247 + 196 * (i % 5), top + 90), day);
            claimed.CopyTo(target);
            Assert.True(reader.ReadWinterSignIn(page, out day), $"Checked day {i + 1}");
            Assert.Null(day);
        }
    }

    [Local]
    public void ExtraShopMovesSignInAndBothPartsOfTheButtonAreRequired()
    {
        using var reader = new GameScreenReader(Assets, limited: true);
        foreach (string name in new[] { "sweep-185-8", "sweep-185-2" })
        {
            using var bgr = Load(name);
            var frame = new FrameStamp(1, 1, Qpc.Now);
            Assert.Equal(new ScreenPoint(267, 653), reader.ReadBgr(frame, bgr).LimitedSignIn);
            using var noText = bgr.Clone();
            Cv2.Rectangle(noText, new Rect(228, 663, 78, 22), Scalar.Black, -1);
            Assert.Null(reader.ReadBgr(frame, noText).LimitedSignIn);
            Cv2.Rectangle(bgr, new Rect(228, 614, 78, 46), Scalar.Black, -1);
            Assert.Null(reader.ReadBgr(frame, bgr).LimitedSignIn);
        }
        foreach (string name in new[] { "sweep-152-12", "sweep-185-10", "weapon3" })
        {
            using var bgr = Load(name);
            Assert.Null(reader.ReadBgr(new(1, 1, Qpc.Now), bgr).LimitedSignIn);
        }
    }

    [Local]
    public Task LoginGiftThenBothBannersWithoutTheTimedKeySale() => VerifyBanners(false);

    [Local]
    public Task LoginGiftThenBothBannersWithTheExchangeShop() => VerifyBanners(true);

    private static async Task VerifyBanners(bool shop)
    {
        int receipts = 0, read = 0;
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var signIn = new LimitedSignIn(Assets, () =>
        {
            if (read == receipts) return false;
            read = receipts;
            return true;
        });
        using var modal = new PresetConfirmation(ocr, signIn, systemAssets: Assets,
            winterSignInConfirmed: () => receipts++);
        long sequence = 0;
        await Play("entry185", new(247, 391));
        Assert.Equal(0, receipts);
        await Play("gift152", new(642, 647));
        await Play("claimed152", new(574, 653), 50);
        Assert.Equal(1, receipts);
        string first = shop ? "sweep-185-2" : "summon";
        string second = shop ? "sweep-185-8" : "summon2";
        var entry = new ScreenPoint(shop ? 267 : 168, 653);
        await Play(first, entry);
        await Play("oldfull", TenDaySignInPage.Close);
        Assert.Equal(2, receipts);
        await Play(first, new(111, 256));
        Assert.False(signIn.Completion.IsCompleted);
        await Play(second, entry);
        await Play("marked", TenDaySignInPage.Close);
        Assert.Equal(3, receipts);
        await Play(second, new(111, 362));
        await Play(shop ? "sweep-185-10" : "sweep-152-12", new(40, 48));
        await Play("home", null);
        Assert.True(signIn.Completion.IsCompletedSuccessfully);
        Assert.Equal(0, ocr.Submissions);
        Assert.DoesNotContain(device.Presses, p => p.X > 620 && p.Y > 530 && p != new ScreenPoint(642, 647));

        async Task Play(string name, ScreenPoint? target, int tolerance = 5)
        {
            using var image = Load(name);
            var pixels = SimulationReplay.ToCapture(image);
            int presses = device.Presses.Count;
            long end = Qpc.Now + Qpc.Milliseconds(6000);
            do
            {
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                modal.Recognize(stamp, pixels);
                modal.Decide(stamp, touch);
                await Task.Delay(45);
                if (device.Presses.Count == presses) continue;
                var actual = device.Presses.Last();
                Assert.True(target is { } hit && Math.Abs(hit.X - actual.X) <= tolerance &&
                    Math.Abs(hit.Y - actual.Y) <= tolerance, $"{name}: {actual}, expected {target}");
                await Task.Delay(85);
                return;
            } while (Qpc.Now < end && !signIn.Completion.IsCompleted);
            Assert.True(!target.HasValue, $"{name}: {receipts} receipts, {signIn.Completion.Exception}");
        }
    }

    [Local]
    public async Task DisabledOptionClosesCalendarWithoutClaiming()
    {
        using var frame = Load("entry152");
        var pixels = SimulationReplay.ToCapture(frame);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var idle = new LimitedSignIn(Assets, () => false);
        using var modal = new PresetConfirmation(ocr, idle, systemAssets: Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        for (int i = 1; i <= 6; i++)
        {
            Assert.True(touch.TryStamp(i, out var stamp));
            modal.Recognize(stamp, pixels);
            modal.Decide(stamp, touch);
            await Task.Delay(40);
        }
        Assert.Equal(TenDaySignInPage.Close, Assert.Single(device.Presses));
    }
}
