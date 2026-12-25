using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class FestivalGiftTests
{
    private static readonly ScreenPoint Free = new(733, 381);
    private static readonly ScreenPoint Close = new(1177, 131);
    private static readonly string Root = FindRoot();
    private static string Assets => Path.Combine(Root, "assets");
    private static string Frames => Path.Combine(Root, "tests/fixtures/runtime/festival-20261225");

    // Render new 1280x720 panels from independently captured controls, never from the
    // templates being tested. Names and locations are test data, not game constants.
    [Local]
    public async Task SimulatedFestivalPanelsNeverPressThePaidRow()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var failures = new List<string>();
        foreach (var (name, x, y, cx, cy, scale) in new[]
        {
            ("lantern", 580, 334, 1132, 108, 1d),
            ("blossom", 847, 405, 1200, 125, 1d),
            ("snow", 672, 361, 1178, 148, 1d),
            ("small", 773, 384, 1160, 134, .96),
            ("large", 626, 339, 1186, 101, 1.04),
            ("autumn", 700, 412, 1151, 102, .97),
            ("moon", 815, 365, 1181, 111, 1.03),
            ("paid", 721, 396, 1195, 124, 1d),
            ("covered", 766, 315, 1158, 115, 1d),
            ("no-close", 667, 380, 1177, 131, 1d),
        })
        {
            bool valid = name is not ("paid" or "covered" or "no-close");
            using var modal = new PresetConfirmation(ocr, new Probe(), systemAssets: Assets);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            int sequence = 0;
            foreach (bool sold in valid ? new[] { false, true } : new[] { false })
            {
                using var mock = RenderPanel(name, x, y, cx, cy, scale, sold);
                if (Environment.GetEnvironmentVariable("NINJA3_FESTIVAL_MOCK_OUTPUT") is { Length: > 0 } folder)
                    Assert.True(Cv2.ImWrite(Path.Combine(folder, name + (sold ? "-sold" : "") + ".png"), mock));
                var pixels = SimulationReplay.ToCapture(mock);
                for (int i = 0; i < 5; i++)
                {
                    Assert.True(touch.TryStamp(++sequence, out var stamp));
                    modal.Recognize(stamp, pixels);
                    modal.Decide(stamp, touch);
                    await Task.Delay(42);
                }
            }
            var taps = device.Presses.ToArray();
            if (valid ? taps.Length != 2 || !Near(taps[0], x, y) || !Near(taps[1], cx, cy) : taps.Length != 0)
                failures.Add($"{name} {taps.Length} taps: {string.Join(", ", taps.AsEnumerable())}");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

        static bool Near(ScreenPoint actual, int x, int y) => Math.Abs(actual.X - x) <= 2 && Math.Abs(actual.Y - y) <= 2;
    }

    private static Mat RenderPanel(string name, int x, int y, int cx, int cy, double scale, bool sold)
    {
        var panel = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(42, 32, 25));
        Scalar accent = name switch
        {
            "lantern" => new(57, 64, 183), "blossom" => new(148, 105, 191), "snow" => new(160, 91, 42),
            "small" => new(101, 113, 27), _ => new(133, 77, 80)
        };
        using var available = Load("after");
        using var unavailable = Load("claimed");
        var ink = new Scalar(55, 44, 47);
        var gold = new Scalar(125, 210, 249);
        var light = new Scalar(213, 239, 252);
        Cv2.Rectangle(panel, new Rect(145, cy, cx - 143, 645 - cy), accent, -1);
        Cv2.Rectangle(panel, new Rect(155, cy + 10, cx - 165, 625 - cy), gold, 2);
        Label($"MOCK   /   {name.ToUpperInvariant()}", 192, cy + 65, 1.1, light);
        Label("FESTIVAL   /   LIMITED OFFER", 192, cy + 108, .56, gold);
        for (int i = 0; i < 2; i++)
        {
            int row = i == 0 ? y : 549;
            Cv2.Rectangle(panel, new Rect(184, row - 62, 775, 124), light, -1);
            Label(i == 0 ? "01" : "02", 213, row + 9, .85, ink);
            for (int j = 0; j < 2; j++)
            {
                int px = 308 + j * 86;
                Cv2.Rectangle(panel, new Rect(px - 34, row - 34, 68, 68), ink, -1);
                Cv2.Circle(panel, new Point(px, row), 19, j == 0 ? gold : light, -1, LineTypes.AntiAlias);
                Cv2.Circle(panel, new Point(px, row), 13, ink, 2, LineTypes.AntiAlias);
            }
        }
        for (int i = 0; i < 3; i++)
        {
            int px = 1010 + (i % 2) * 58, py = 270 + i * 112;
            Cv2.Line(panel, new Point(px, cy + 11), new Point(px, py), gold, 2);
            Cv2.Circle(panel, new Point(px, py), 33, light, -1, LineTypes.AntiAlias);
            Cv2.Circle(panel, new Point(px, py), 21, gold, 3, LineTypes.AntiAlias);
        }
        Draw(available, new(694, 531, 140, 50), 763, 549, 1);
        if (name != "no-close") Draw(available, new(1149, 106, 56, 50), cx, cy, scale);
        if (sold) Draw(unavailable, new(664, 296, 146, 142), x, y, scale);
        else if (name == "paid") Draw(available, new(694, 531, 140, 50), x, y, scale);
        else Draw(available, new(663, 356, 140, 50), x, y, scale);
        if (name == "covered") Cv2.Rectangle(panel, new Rect(x - 45, y - 14, 43, 27), ink, -1);
        if (name == "snow")
        {
            var random = new Random(25);
            for (int i = 0; i < 180; i++)
                Cv2.Circle(panel, new Point(random.Next(1280), random.Next(720)), random.Next(1, 5), Scalar.White, -1);
            Cv2.Circle(panel, new Point(x - 55, y - 10), 3, Scalar.White, -1);
            Cv2.GaussianBlur(panel, panel, new Size(3, 3), .6);
        }
        return panel;

        void Label(string text, int left, int top, double size, Scalar color) =>
            Cv2.PutText(panel, text, new Point(left, top), HersheyFonts.HersheyDuplex, size, color, 2, LineTypes.AntiAlias);
        void Draw(Mat source, Rect control, int px, int py, double zoom)
        {
            using var part = new Mat(source, control);
            int width = (int)Math.Round(control.Width * zoom), height = (int)Math.Round(control.Height * zoom);
            using var target = new Mat(panel, new Rect(px - width / 2, py - height / 2, width, height));
            Cv2.Resize(part, target, target.Size());
        }
    }

    [Local]
    public void RealFramesRequireTheWholeFreeButtonOrSoldStampAndClose()
    {
        using var reader = new GameScreenReader(Assets, systemControlsOnly: true);
        long sequence = 0;
        GameScreen? Read(Mat image) => reader.ReadFestivalGift(new(++sequence, 1, Qpc.Now), image);
        foreach (string name in new[] { "before", "trigger", "after", "152-before", "185-before", "claimed" })
        {
            using var bgr = Load(name);
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            using var raw = rgba.Flip(FlipMode.X);
            Assert.True(GameScreenReader.MayShowFestivalGift(raw), name);
            var gift = Read(rgba);
            Assert.Equal(GameScene.FestivalGift, gift?.Scene);
            Assert.Equal(Close, gift?.Back);
            Assert.Equal(name is "185-before" or "claimed" ? (ScreenPoint?)null : Free, gift?.Entry);
            Cv2.Rectangle(rgba, new Rect(1140, 100, 70, 65), Scalar.Black, -1);
            Assert.Null(Read(rgba));
        }

        using var original = Load("152-before");
        using var panel = original.CvtColor(ColorConversionCodes.BGR2RGBA);
        // Changing the title and the decoration does not remove the free offer.
        Cv2.Rectangle(panel, new Rect(210, 95, 700, 186), Scalar.Black, -1);
        Cv2.Rectangle(panel, new Rect(920, 169, 262, 482), Scalar.Black, -1);
        Assert.Equal(Free, Read(panel)?.Entry);
        using var free = new Mat(panel, new Rect(663, 357, 140, 48));
        using var paid = new Mat(panel, new Rect(694, 532, 140, 48));
        Cv2.Rectangle(panel, new Rect(688, 369, 44, 25), Scalar.Black, -1);
        Assert.Null(Read(panel));
        paid.CopyTo(free);
        Assert.Null(Read(panel));
        using var done = Load("185-before");
        using var sold = done.CvtColor(ColorConversionCodes.BGR2RGBA);
        Cv2.Rectangle(sold, new Rect(650, 280, 176, 159), Scalar.Black, -1);
        Assert.Null(Read(sold));
    }

    [Local]
    public async Task ClaimOnlyOnceConfirmRewardThenCloseAndReturnControl()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var underlying = new Probe();
        int calendar = 0;
        using var guard = new PresetConfirmation(ocr, underlying, systemAssets: Assets,
            winterSignInConfirmed: () => calendar++);
        var device = new MockTouch { ExpireOnce = [Free, Close] };
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        // An unrelated reward without a prior free tap belongs to the underlying activity.
        await Play("reward", 0);
        int previous = underlying.Decisions;
        Assert.True(previous > 0);
        await Play("trigger", 1);
        await Play("after", 1);
        await Play("reward", 2);
        await Play("claimed", 3);
        Assert.Equal(previous, underlying.Decisions);
        Assert.Equal(0, calendar);
        await Play("home", 3);
        Assert.True(underlying.Decisions > previous);
        Assert.Empty(device.ExpireOnce!);
        Assert.Equal([Free, new ScreenPoint(642, 647), Close], device.Presses);

        async Task Play(string name, int count)
        {
            using var image = Load(name);
            var pixels = SimulationReplay.ToCapture(image);
            for (int i = 0; i < 35; i++)
            {
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                guard.Recognize(stamp, pixels);
                guard.Decide(stamp, touch);
                await Task.Delay(35);
                if (i >= 4 && Volatile.Read(ref device.UpCount) >= count) break;
            }
            Assert.True(device.Presses.Count == count, $"{name}: {string.Join(", ", device.Presses)}");
        }
    }

    [Local]
    public async Task SoldOutOnLoginOnlyClosesThePanel()
    {
        using var image = Load("185-before");
        var pixels = SimulationReplay.ToCapture(image);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var probe = new Probe();
        using var guard = new PresetConfirmation(ocr, probe, systemAssets: Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var home = Load("185-home");
        for (int i = 1; i <= 11; i++)
        {
            if (i == 9) pixels = SimulationReplay.ToCapture(home);
            Assert.True(touch.TryStamp(i, out var stamp));
            guard.Recognize(stamp, pixels);
            guard.Decide(stamp, touch);
            await Task.Delay(40);
        }
        Assert.Equal(Close, Assert.Single(device.Presses));
        Assert.True(probe.Decisions > 0);
    }

    private sealed class Probe : IFramePolicy
    {
        public int Decisions { get; private set; }
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) => Decisions++;
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
        return "";
    }

    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Frames, name + ".png"));

    private sealed class LocalAttribute : FactAttribute
    {
        public LocalAttribute()
        {
            if (!File.Exists(Path.Combine(Frames, "trigger.png")) || !File.Exists(Path.Combine(Frames, "reward.png")) ||
                !File.Exists(Path.Combine(Assets, "daily-cleanup/festival-free.png")))
                Skip = "需要本地节日礼包、奖励确认实拍和识别模板。";
        }
    }
}
