using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class ArenaGaleTests : IDisposable
{
    private readonly DirectoryInfo storage = Directory.CreateTempSubdirectory("Ninja3-Gale-");
    private static readonly DateOnly Day = new(2026, 12, 23);
    private DailyProgress Progress(int index = 0) => new(storage.FullName, index, storage.FullName);
    public void Dispose() => storage.Delete(true);

    [Fact]
    public void StartIsNotSettlementAndResetIsPerInstanceAtFive()
    {
        var before = new DateTimeOffset(2026, 12, 24, 4, 59, 59, TimeSpan.FromHours(8));
        Assert.Equal(Day, DailyProgress.GameDay(before));
        Assert.Null(Progress().ReadArenaGale(Day));
        Progress().RecordArenaGale(Day, settled: false);
        Assert.False(Progress().ReadArenaGale(Day)!.Settled);
        Progress().RecordArenaGale(Day, settled: true);
        Assert.True(Progress().ReadArenaGale(Day)!.Settled);
        Assert.Null(Progress(1).ReadArenaGale(Day));
        Assert.Null(Progress().ReadArenaGale(DailyProgress.GameDay(before.AddSeconds(1))));
    }

    [LocalGale]
    public async Task OneRoundOnlyUsesFreeCheckboxAndRelayAndNeedsFinalScore()
    {
        await using var ocr = new OcrQueue(Assets);
        using var gale = Activities.ArenaGale.Factory(Assets, ocr, Progress(), Day, _ => { }, () => 0);
        var device = new MockTouch { ExpireOnce = [new(980, 629)] };
        using var replay = new Replay(gale, device);
        await replay.Ready;
        await replay.Press("home", new(1110, 625));
        await replay.Idle("home", 750);
        await replay.Press("duel-menu", new(430, 400));
        await replay.Press("arena", new(690, 562));
        await replay.Press("gale", new(680, 630));
        await replay.Idle("prep-down", 700);
        await replay.Press("unchecked", new(1068, 352));
        await replay.Press("ready", new(1068, 453));
        Assert.Null(Progress().ReadArenaGale(Day));
        await replay.Press("prep-final", new(980, 629));
        Assert.Empty(device.ExpireOnce!);
        await replay.Idle("prep-final", 750);
        Assert.False(Progress().ReadArenaGale(Day)!.Settled);
        await replay.Idle("trial/34");
        await replay.Idle("trial/91");
        await replay.Press("trial/104", new(445, 351));
        await replay.Idle("trial/104", 750);
        foreach (string name in new[] { "trial/114", "trial/138", "trial/181", "trial/195", "trial/210" })
            await replay.Idle(name);
        await replay.Press("result", new(468, 653));
        Assert.False(Progress().ReadArenaGale(Day)!.Settled);
        await replay.Press("score", new(1034, 658));
        Assert.True(Progress().ReadArenaGale(Day)!.Settled);
        await replay.Idle("score", 750);
        await replay.Press("score-lobby", new(60, 48));
        await replay.Press("back-duel", new(75, 55));
        await replay.Idle("back-home", 800);
        Assert.True(await gale.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(12, device.Presses.Count);
    }

    [LocalGale]
    public async Task RankedLayoutAndRewardCountdownUseThePlayersActualRow()
    {
        await using var ocr = new OcrQueue(Assets);
        using var gale = new ArenaGale(Assets, ocr, Progress(), Day, _ => { });
        using (var replay = new Replay(gale, new()))
        {
            await replay.Ready;
            await replay.Press("ranked-classic", new(1110, 562));
            await replay.Press("ranked-selected", new(1100, 630));
            await replay.Press("post-ready", new(1068, 453));
            Assert.Null(Progress().ReadArenaGale(Day));
        }
        using var rewards = new ArenaRewards(Assets, ocr);
        using var returning = new Replay(rewards, new());
        await returning.Ready;
        await returning.Press("post", new(60, 50));
        await returning.Press("back-duel", new(75, 55));
        await returning.Idle("back-home", 800);
        await rewards.Completion.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [LocalGale]
    public async Task FourCurrenciesAndOneRiceCanDisableScrollAndReturnFromInterruptedPreparation()
    {
        await using var ocr = new OcrQueue(Assets);
        using var gale = new ArenaGale(Assets, ocr, Progress(), Day, _ => { });
        using (var replay = new Replay(gale, new()))
        {
            await replay.Ready;
            await replay.Press("ready-185", new(1068, 453));
            Assert.Null(Progress().ReadArenaGale(Day));
        }

        using var navigation = new TaskMenuNavigation(Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var prep = Load("ready-185");
        var pixels = SimulationReplay.ToCapture(prep);
        for (long i = 1; i <= 8 && device.Presses.IsEmpty; i++)
        {
            Assert.True(touch.TryStamp(i, out var frame));
            navigation.Recognize(frame, pixels);
            navigation.ReturnToHome(frame, touch);
            await Task.Delay(60);
        }
        Assert.Equal(new ScreenPoint(60, 48), Assert.Single(device.Presses));
    }

    [LocalGale]
    public async Task TwoNinjasUseOneFreeRelayAndSettleWithoutRankingPopup()
    {
        await using var ocr = new OcrQueue(Assets);
        using var gale = new ArenaGale(Assets, ocr, Progress(1), Day, _ => { });
        using var replay = new Replay(gale, new());
        await replay.Ready;
        await replay.Press("ready-185", new(1068, 453));
        await replay.Press("start-185", new(980, 629));
        await replay.Idle("run-185", 750);
        Assert.False(Progress(1).ReadArenaGale(Day)!.Settled);
        await replay.Press("relay-185", new(546, 351));
        await replay.Idle("relay-185", 750);
        await replay.Idle("trial/138");
        await replay.Press("score-185", new(1034, 658));
        Assert.True(Progress(1).ReadArenaGale(Day)!.Settled);
        await replay.Idle("home-185", 800);
        Assert.True(await gale.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [LocalGale]
    public async Task RestartCannotSpendAnotherRiceAfterAnUnconfirmedPress()
    {
        Progress().RecordArenaGale(Day, settled: false);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var gale = new ArenaGale(Assets, ocr, Progress(), Day, _ => { });
        using var replay = new Replay(gale, new());
        await replay.Ready;
        await replay.Idle("prep-final");
        await Assert.ThrowsAsync<ActivityDeferredTodayException>(() => gale.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(Progress().ReadArenaGale(Day)!.Settled);
    }

    [LocalGale]
    public void RejectPaidOrAmbiguousChoicesEvenIfOtherAnchorsMatch()
    {
        using var image = Load("prep-final");
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var bgra = image.CvtColor(ColorConversionCodes.BGR2BGRA);
        OcrQueue.Word[] labels = [new("3", 891, 45, 18, 17), new("疾风模式", 827, 284, 88, 26),
            new("传送符", 826, 337, 84, 31), new("替身卷轴", 826, 436, 119, 36),
            new("本周免费次数：10", 919, 341, 126, 25)];
        ScreenPoint? Read() => ArenaGale.Prepare(labels, bgra, bgra, rgba);
        Assert.Equal(new ScreenPoint(980, 629), Read());
        Assert.Equal(new ScreenPoint(60, 48), ArenaGale.Prepare(labels, bgra, bgra, rgba, reservedRice: 3));
        Assert.Equal(new ScreenPoint(980, 629), ArenaGale.Prepare(labels, bgra, bgra, rgba, reservedRice: 2));
        labels[4] = labels[4] with { Text = "本周免费次数：0" };
        Assert.Equal(new ScreenPoint(1068, 352), Read());
        labels[4] = labels[4] with { Text = "20" };
        Assert.Null(Read());
        labels[0] = labels[0] with { Text = "0" };
        Assert.Equal(new ScreenPoint(60, 48), Read());
        labels[1] = labels[1] with { Text = "经典模式" };
        Assert.Null(Read());

        using var course = new WorkshopCourse();
        using var free = Load("trial/104");
        using var paid = Load("trial/138");
        using var paidRgba = paid.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var freeRgba = free.CvtColor(ColorConversionCodes.BGR2RGBA);
        Assert.Null(ArenaGale.FreeRelay(paidRgba, course));
        var banner = new Rect(534, 583, 210, 30);
        using var source = new Mat(freeRgba, banner);
        using var target = new Mat(paidRgba, banner);
        source.CopyTo(target);
        Assert.Null(ArenaGale.FreeRelay(paidRgba, course));
        source.SetTo(Scalar.Black);
        Assert.Null(ArenaGale.FreeRelay(freeRgba, course));
    }

    private sealed class Replay(IFramePolicy policy, MockTouch device) : IDisposable
    {
        private readonly TouchLoop touch = new(device);
        private long sequence;
        public Task Ready => touch.Initialized;
        public void Dispose() => touch.Dispose();

        public async Task Press(string name, ScreenPoint expected)
        {
            int before = device.Presses.Count;
            await Play(name, 6000, stopAt: before + 1);
            Assert.True(device.Presses.Count == before + 1, $"No press on {name}: {string.Join(", ", device.Presses)}");
            Assert.Equal(expected, device.Presses.Last());
        }

        public async Task Idle(string name, int ms = 160)
        {
            int before = device.Presses.Count;
            await Play(name, ms);
            Assert.Equal(before, device.Presses.Count);
        }

        private async Task Play(string name, int ms, int? stopAt = null)
        {
            using var image = Load(name);
            byte[] pixels = SimulationReplay.ToCapture(image);
            long end = Qpc.Now + Qpc.Milliseconds(ms);
            do
            {
                Assert.True(touch.TryStamp(++sequence, out var frame));
                policy.Recognize(frame, pixels);
                if (touch.IsCurrent(frame)) policy.Decide(frame, touch);
                await Task.Delay(30);
                if (stopAt is { } count && device.Presses.Count >= count) return;
            } while (Qpc.Now < end);
        }
    }

    private const string Frames = "tests/fixtures/runtime/arena-gale-20261223";
    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Root!, Frames, name + ".png"));
    private static string Assets => Path.Combine(Root!, "assets");
    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalGaleAttribute : FactAttribute
    {
        public LocalGaleAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(Assets, "daily-cleanup/duel-arena-menu.png")) ||
                !File.Exists(Path.Combine(Assets, "ocr/ppocrv6-small/rec.onnx")) ||
                !File.Exists(Path.Combine(root, Frames, "trial/104.png")) ||
                !File.Exists(Path.Combine(root, Frames, "relay-185.png")))
                Skip = "需要本地 152 和 185 疾风模式实拍、入口模板与 OCR 模型。";
        }
    }
}
