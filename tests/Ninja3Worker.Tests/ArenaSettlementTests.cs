using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class ArenaSettlementTests
{
    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private static string Assets => Path.Combine(Root!, "assets");
    private static string Frames => Path.Combine(Root!, "tests/fixtures/runtime/budo-20261224");
    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Frames, name + ".png"));

    private sealed class LocalFramesAttribute : FactAttribute
    {
        public LocalFramesAttribute()
        {
            if (Root is null || !File.Exists(Path.Combine(Assets, "daily-cleanup/arena-previous-coins-title.png")) ||
                !File.Exists(Path.Combine(Frames, "trophy.n3case")) ||
                new[] { "stuck", "aftertrophy", "rank2", "afterrank", "aftercoins", "1-trigger", "duel", "home", "snow-152", "gale-four" }
                    .Any(f => !File.Exists(Path.Combine(Frames, f + ".png"))))
                Skip = "需要 12 月 24 日 152 竞技场结算与维护页本地样本。";
        }
    }

    [LocalFrames]
    public void OriginalIncidentAndAllThreePanelsRequireTheirOwnEvidence()
    {
        var incident = IncidentReplay.Check(Path.Combine(Frames, "trophy.n3case"), Assets);
        Assert.Equal(3, incident.Frames.Length);
        Assert.All(incident.Frames, f => Assert.Equal(new IncidentReplay.Observation("Settlement", new(654, 626)), f.Actual));
        using var reader = new GameScreenReader(Assets, freeAttempts: true, arena: true);
        Check("stuck", 626, [new(600, 223, 130, 37), new(564, 304, 115, 62), new(540, 409, 250, 41),
            new(536, 609, 234, 40), new(300, 472, 700, 4)]);
        Check("aftertrophy", 619, [new(571, 177, 140, 43), new(482, 491, 320, 35), new(540, 582, 205, 74)]);
        Check("rank2", 619, [new(300, 144, 700, 4), new(600, 595, 80, 46)]);
        Check("afterrank", 643, [new(451, 74, 378, 76), new(571, 406, 144, 67), new(525, 604, 231, 78)]);
        foreach (string name in new[] { "aftercoins", "1-trigger", "duel", "home" })
            Assert.Null(Detect(name));

        void Check(string name, int y, Rect[] masks)
        {
            var point = Detect(name);
            Assert.True(point.HasValue, name);
            Assert.InRange(point.Value.X, 610, 660);
            Assert.InRange(point.Value.Y, y - 10, y + 10);
            foreach (var mask in masks) Assert.Null(Detect(name, mask));
        }

        ScreenPoint? Detect(string name, Rect? mask = null)
        {
            using var bgr = Load(name);
            if (mask.HasValue) Cv2.Rectangle(bgr, mask.Value, Scalar.Black, -1);
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            reader.PrepareUprightGray(rgba);
            return reader.ArenaSettlement(rgba);
        }
    }

    [LocalFrames]
    public async Task MissingFourInRiceCounterOnlyAuthorizesTheFreeLoadout()
    {
        using var image = Load("gale-four");
        using var bgra = image.CvtColor(ColorConversionCodes.BGR2BGRA);
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        await using var ocr = new OcrQueue(Assets);
        var sent = new FrameStamp(1, 1, Qpc.Now);
        ocr.Submit(sent, "gale", bgra, new Rect(700, 18, 554, 520));
        OcrQueue.Result? result = null;
        for (int i = 0; i < 160 && result is null; i++)
        {
            await Task.Delay(50);
            result = ocr.TakeConfirmed(new(i + 2, 1, Qpc.Now), item => item.Frame == sent);
        }
        Assert.NotNull(result);
        Assert.Null(result.Error);
        var words = result.Words.Where(w => w.Center.Y > 75).ToArray();
        Assert.Equal(new ScreenPoint(1068, 453), ArenaGale.Prepare(words, bgra, bgra, rgba));
        Assert.Equal(new ScreenPoint(60, 48), ArenaGale.Prepare(words, bgra, bgra, rgba, reservedRice: 4));
        Assert.Equal(new ScreenPoint(60, 48), ArenaGale.Prepare([.. words, new("0", 894, 46, 12, 15)], bgra, bgra, rgba));
        Cv2.Rectangle(rgba, new Rect(895, 56, 9, 2), Scalar.Black, -1);
        Assert.Null(ArenaGale.Prepare(words, bgra, bgra, rgba));
    }

    [LocalFrames]
    public async Task ClosedHallCardDefersBothSnowModesWithoutTappingOrSaving()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        using var reader = new GameScreenReader(Assets, navigation: true, warmSnow: true);
        foreach (string name in new[] { "snow-152", "1-trigger" })
        {
            using var image = Load(name);
            var pixels = SimulationReplay.ToCapture(image);
            using var solo = new WarmSnowDaily(Assets, _ => { });
            using var multi = new WarmSnowMultiplayer(Assets, ocr, _ => { });
            foreach (IActivity policy in new IActivity[] { solo, multi })
            {
                Assert.True(touch.TryStamp(++sequence, out var frame));
                policy.Recognize(frame, pixels);
                policy.Decide(frame, touch);
                Assert.True(policy.Completion.IsFaulted, name);
                await Assert.ThrowsAsync<ActivityMaintenanceException>(() => policy.Completion);
            }
            using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
            Cv2.Rectangle(rgba, new Rect(243, 407, 257, 45), Scalar.Black, -1);
            Assert.NotEqual(WarmSnowPanel.Maintenance, reader.ReadWarmSnowDaily(rgba).Panel);
        }
        Assert.Empty(device.Presses);
    }

    [LocalFrames]
    public void BudoCardRequiresTheDuelHeaderAndBothLinesOfTheEventLogo()
    {
        using var reader = new GameScreenReader(Assets, navigation: true, freeAttempts: true, arena: true);
        Assert.Equal(new ScreenPoint(1132, 389), Detect("duel"));
        foreach (var area in new[] { new Rect(275, 105, 330, 145), new Rect(1018, 149, 225, 132),
            new Rect(1017, 320, 230, 88), new Rect(1065, 407, 167, 44) })
            Assert.Null(Detect("duel", area));
        foreach (string name in new[] { "aftercoins", "1-trigger", "home", "stuck" })
            Assert.Null(Detect(name));

        ScreenPoint? Detect(string name, Rect? mask = null)
        {
            using var bgr = Load(name);
            if (mask.HasValue) Cv2.Rectangle(bgr, mask.Value, Scalar.Black, -1);
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            reader.PrepareUprightGray(rgba);
            return BudoPage.Card(reader, rgba);
        }
    }

    private sealed class LocalBudoAttribute : FactAttribute
    {
        public LocalBudoAttribute()
        {
            if (Root is null || new[] { "home", "duel", "synthetic-play", "synthetic-claim", "synthetic-result", "synthetic-full" }
                    .Any(f => !File.Exists(Path.Combine(Frames, f + ".png"))) ||
                !File.Exists(Path.Combine(Root, "tests/fixtures/evidence/2026-12-14/training185-combat/ground-coins.png")) ||
                !Directory.Exists(Path.Combine(Assets, "ocr/ppocrv6-small")))
                Skip = "需要本地武道会合成任务页、训练所 HUD 和 OCR。";
        }
    }

    [LocalBudo]
    public async Task BudoUsesRealOcrOnSyntheticMenusAndDoesNotCountAPressAsAReward()
    {
        var now = new DateTimeOffset(2026, 12, 28, 20, 1, 0, TimeSpan.FromHours(8));
        var progress = new BudoProgress(BudoSchedule.Current(now)!);
        await using var ocr = new OcrQueue(Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        List<string> log = [];
        using var activity = new BudoActivity(Assets, ocr, progress, log.Add, () => now);
        long sequence = 0;
        await Play("home", new(1110, 625));
        await Play("duel", new(1132, 389));
        await Play("synthetic-play", new(963, 611));
        await Play("synthetic-play", null, 950);
        Assert.False(progress.CanStart("场次", 2));
        await Play("ground", new(190, 620));
        Assert.Equal(CaptureContext.Combat, activity.CaptureMode);
        await Play("synthetic-result", new(610, 610));
        await Play("synthetic-claim", new(957, 330));
        Assert.False(activity.Completion.IsCompleted);
        await Play("synthetic-full", new(51, 46));
        await Play("duel", new(75, 55));
        await Play("home", null, 1200);
        Assert.True(activity.Completion.IsCompletedSuccessfully);
        Assert.Contains("已全部领取", activity.CompletionStatus);

        async Task Play(string name, ScreenPoint? expected, int milliseconds = 7500)
        {
            using var image = name == "ground" ? Cv2.ImRead(Path.Combine(Root!,
                "tests/fixtures/evidence/2026-12-14/training185-combat/ground-coins.png")) : Load(name);
            if (name == "synthetic-full")
            {
                using var arrow = Cv2.ImRead(Path.Combine(Assets, "family-war/list-back.png"));
                using var region = image[new Rect(51 - arrow.Width / 2, 46 - arrow.Height / 2, arrow.Width, arrow.Height)];
                arrow.CopyTo(region);
            }
            int count = device.Presses.Count;
            var pixels = SimulationReplay.ToCapture(image);
            long until = Qpc.Now + Qpc.Milliseconds(milliseconds);
            do
            {
                Assert.True(touch.TryStamp(++sequence, out var frame));
                activity.Recognize(frame, pixels);
                activity.Decide(frame, touch);
                await Task.Delay(35);
                if (device.Presses.Count != count)
                {
                    if (name == "synthetic-result" && device.Presses.Last().X is 190 or 1090)
                    {
                        // A ground gesture can finish before the first post-combat frame cancels the plan.
                        Assert.Equal(CaptureContext.Work, activity.CaptureMode);
                        count = device.Presses.Count;
                        continue;
                    }
                    Assert.True(expected.HasValue, name);
                    var actual = device.Presses.Last();
                    if (name == "ground")
                    {
                        Assert.Contains(actual.X, new[] { 190, 1090 });
                        return;
                    }
                    Assert.InRange(Math.Abs(actual.X - expected.Value.X), 0, 15);
                    Assert.InRange(Math.Abs(actual.Y - expected.Value.Y), 0, 12);
                    return;
                }
            } while (Qpc.Now < until && !activity.Completion.IsCompleted);
            Assert.True(!expected.HasValue, $"{name} {activity.Completion.Exception} {string.Join(" / ", log)}");
        }
    }

    [LocalFrames]
    public async Task CrossTaskNavigationRechecksEachLayerAndDoesNotRepeatHeldButtons()
    {
        using var navigation = new TaskMenuNavigation(Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        foreach (var (name, y) in new[] { ("stuck", 626), ("rank2", 619), ("afterrank", 643),
            ("aftercoins", 48), ("duel", 55) })
        {
            using var bgr = Load(name);
            var pixels = SimulationReplay.ToCapture(bgr);
            int count = device.Presses.Count;
            device.Entered.Reset();
            Tick(pixels);
            Assert.Equal(count, device.Presses.Count);
            Tick(pixels);
            Assert.True(device.Entered.Wait(500), name + navigation.ReturnDiagnostic);
            Assert.InRange(device.Presses.Last().Y, y - 10, y + 10);
            await Task.Delay(800);
            Tick(pixels);
            Tick(pixels);
            Assert.Equal(count + 1, device.Presses.Count);
        }
        using var home = Load("home");
        Assert.True(touch.TryStamp(++sequence, out var last));
        navigation.Recognize(last, SimulationReplay.ToCapture(home));
        Assert.False(navigation.ReturnToHome(last, touch));
        Assert.Equal(5, device.Presses.Count);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            navigation.Recognize(frame, pixels);
            Assert.True(navigation.ReturnToHome(frame, touch));
        }
    }
}
