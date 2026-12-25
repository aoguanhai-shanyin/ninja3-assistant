using System.Collections.Concurrent;
using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class VillageRecheckTests
{
    private const string Screens = "tests/fixtures/evidence/2026-12-19/weekend-185/";
    private const string FourRice = Screens + "075738-949.png";
    private const string FiveRice = Screens + "082245-485.png";
    private const string NoRice = Screens + "082306-837.png";
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 8, 0, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData(5, 150, 150)]
    [InlineData(5, 165, 0)]
    [InlineData(4, 195, 30)]
    [InlineData(4, 194, 180)]
    [InlineData(4, 180, 180)]
    [InlineData(4, 179, 180)]
    [InlineData(8, 31, 60)]
    [InlineData(9, 0, 30)]
    [InlineData(5, null, 150)]
    [InlineData(10, null, 0)]
    public void EachRecoveryRecomputesWhatMustBeKeptForTraining(int food, int? deadlineMinutes, int waitMinutes)
    {
        DateTimeOffset? deadline = deadlineMinutes is { } value ? Start.AddMinutes(value) : null;
        Assert.Equal(Start.AddMinutes(waitMinutes), VillageSweep.EarliestSweep(food, deadline, Start));
    }

    [Fact]
    public void AfterRenewalTheLiveBalanceAndNewDeadlineReplaceTheOldReserve()
    {
        Assert.Equal(Start.AddMinutes(30), VillageSweep.EarliestSweep(9, Start, Start));
        var renewed = Start.AddMinutes(1);
        Assert.Equal(renewed.AddMinutes(30), VillageSweep.EarliestSweep(4, renewed.AddHours(23), renewed));
    }

    [Fact]
    public void RiceRecoveryKeepsItsFullDeadlineAcrossTheFiveAmReset()
    {
        var reset = Start.AddHours(21);
        var last = reset.AddMinutes(-30).AddSeconds(-1);
        Assert.Equal(reset.AddSeconds(-1), VillageSweep.EarliestSweep(4, reset.AddHours(8), last));
        Assert.Equal(reset, VillageSweep.EarliestSweep(4, reset.AddHours(8), reset.AddMinutes(-30)));
        Assert.Equal(reset.AddSeconds(1), VillageSweep.EarliestSweep(4, reset.AddHours(8), reset.AddMinutes(-30).AddSeconds(1)));
        var beforeReset = reset.AddMinutes(-1).ToUniversalTime();
        Assert.Equal(reset.AddMinutes(149), VillageSweep.EarliestSweep(0, reset.AddHours(8), beforeReset));
        Assert.Equal(reset.AddMinutes(299), VillageSweep.EarliestSweep(0, null, beforeReset));
    }

    [Fact]
    public void OnlyACompleteScanProvesThereAreNoAttemptsLeft()
    {
        var stages = new VillageSweep.StageScan();
        stages.Unavailable.UnionWith([2, 3, 4, 5]);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(VillageSweep.ScanAction.Right, stages.Next(1, 5, 1162));
            stages.RememberRightSwipe(5, 1162);
        }
        Assert.Equal(VillageSweep.ScanAction.Incomplete, stages.Next(1, 5, 1162));
        stages.Unavailable.Add(1);
        Assert.Equal(VillageSweep.ScanAction.Complete, stages.Next(1, 5, 1162));
    }

    [Fact]
    public void ReturnAcrossKnownStagesRenewsTheTimeoutOnlyWhenItReachesAnEarlierHeading()
    {
        // 152 reached the locked card after stage 46 at 08:38:20. The return across
        // previously classified stages was still making progress when the old timer expired at 08:39:02.
        var stages = new VillageSweep.StageScan();
        stages.Unavailable.UnionWith(Enumerable.Range(31, 16));
        var renewals = new List<int>();
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(VillageSweep.ScanAction.Right, Read(43, 46));
            stages.RememberRightSwipe(46, 930);
        }
        Assert.Equal(VillageSweep.ScanAction.Left, Read(43, 46));
        Assert.Empty(renewals);
        Assert.Equal(VillageSweep.ScanAction.Left, Read(40, 44));
        Assert.Equal(VillageSweep.ScanAction.Left, Read(36, 41));
        Assert.Equal(VillageSweep.ScanAction.Left, Read(33, 38));
        Assert.Equal([40, 36, 33], renewals);

        for (int i = 0; i < 10; i++)
            Assert.Equal(VillageSweep.ScanAction.Left, Read(33, 38));
        Assert.Equal(VillageSweep.ScanAction.Left, Read(36, 41));
        Assert.Equal(VillageSweep.ScanAction.Left, Read(33, 38));
        Assert.Equal([40, 36, 33], renewals);
        Assert.Equal(VillageSweep.ScanAction.Left, Read(31, 36));
        Assert.Equal([40, 36, 33, 31], renewals);
        Assert.True(stages.Unavailable.SetEquals(Enumerable.Range(31, 16)));

        VillageSweep.ScanAction Read(int lowest, int highest) =>
            stages.Next(lowest, highest, highest == 46 ? 930 : 1150, lockedEndCard: highest == 46,
                onReturnProgress: () => renewals.Add(lowest));
    }

    [LocalReplay]
    [InlineData(FourRice, 30)]
    [InlineData(NoRice, 150)]
    [InlineData(FourRice, null)]
    public async Task OnlyKnownLowBalancesScheduleAnotherCheckWithoutTouching(string file, int? minutes)
    {
        string assets = Path.Combine(Root!, "assets");
        using var image = Cv2.ImRead(Path.Combine(Root!, file));
        if (minutes is null)
            Cv2.Rectangle(image, new Rect(1160, 15, 65, 60), Scalar.Black, -1);
        byte[] pixels = SimulationReplay.ToCapture(image);
        await using var ocr = new OcrQueue(assets);
        using IVillageActivity village = new VillageSweep(assets, ocr, () => Start.AddHours(8), () => Start);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long until = Qpc.Now + Qpc.Milliseconds(8000);
        for (long sequence = 1; !village.Completion.IsCompleted && Qpc.Now < until; sequence++)
        {
            Assert.True(touch.TryStamp(sequence, out var frame));
            village.Recognize(frame, pixels);
            village.Decide(frame, touch);
            if (minutes is null && ocr.Submissions >= 3) break;
            await Task.Delay(25);
        }
        Assert.Empty(device.Presses);
        if (minutes is null)
        {
            Assert.True(ocr.Submissions >= 3);
            Assert.False(village.Completion.IsCompleted);
            Assert.Null(village.RecheckAt);
            return;
        }
        await village.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(Start.AddMinutes(minutes.Value), village.RecheckAt);
    }

    [LocalReplay(FiveRice)]
    [InlineData(FiveRice, true)]
    [InlineData(FourRice, false)]
    [InlineData(NoRice, false)]
    public void FiveRiceRequiresTheCompleteSingleDigit(string file, bool expected)
    {
        using var image = Cv2.ImRead(Path.Combine(Root!, file));
        using var wallet = new Mat();
        Cv2.CvtColor(image, wallet, ColorConversionCodes.BGR2BGRA);
        Assert.Equal(expected, VillageSweep.ShowsFiveRice(wallet));
        if (!expected) return;

        using var digit = new Mat(wallet, new Rect(1193, 42, 8, 13));
        using var extra = new Mat(wallet, new Rect(1181, 42, 8, 13));
        digit.CopyTo(extra);
        Assert.False(VillageSweep.ShowsFiveRice(wallet));
        extra.SetTo(Scalar.Black);
        Assert.True(VillageSweep.ShowsFiveRice(wallet));
        wallet.Set(54, 1201, new Vec4b(255, 255, 255, 255));
        Assert.False(VillageSweep.ShowsFiveRice(wallet));
        wallet.Set(54, 1201, new Vec4b(0, 0, 0, 255));
        Cv2.Rectangle(wallet, new Rect(1194, 44, 2, 2), Scalar.Black, -1);
        Assert.False(VillageSweep.ShowsFiveRice(wallet));
        digit.SetTo(Scalar.Black);
        Assert.False(VillageSweep.ShowsFiveRice(wallet));
    }

    [Fact]
    public void FiveRiceRejectsOneAndMissingWallet()
    {
        using var wallet = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Rectangle(wallet, new Rect(1195, 42, 4, 2), Scalar.White, -1);
        Cv2.Rectangle(wallet, new Rect(1197, 44, 2, 10), Scalar.White, -1);
        Assert.True(VillageSweep.ShowsSingleRice(wallet));
        Assert.False(VillageSweep.ShowsFiveRice(wallet));
        using var cropped = new Mat(wallet, new Rect(0, 0, 1173, 720));
        Assert.False(VillageSweep.ShowsFiveRice(cropped));
    }

    [LocalReplay(FiveRice)]
    [InlineData(480, 180, false)]
    [InlineData(195, 330, false)]
    [InlineData(480, 180, true)]
    public async Task SchedulerWaitsForFiveRiceThenSweepsOnceAndRechecksFromZero(
        int houseMinutes, int nextMinutes, bool acrossReset)
    {
        string assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(assets);
        var start = acrossReset ? Start.AddHours(20).AddMinutes(59) : Start;
        var now = start;
        var checks = new ConcurrentQueue<DateTimeOffset?>();
        int starts = 0;
        using var daily = new DailySequence(_ => { }, clock: () => now, stayOnline: true);
        daily.AddLongRunning("忍村试炼", () =>
        {
            Interlocked.Increment(ref starts);
            var village = new VillageSweep(assets, ocr, () => start.AddMinutes(houseMinutes), () => now);
            return new(village, village, village.Completion, () => checks.Enqueue(village.RecheckAt),
                RecheckAt: () => village.RecheckAt);
        }, periodic: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        await Until(Capture(FourRice), () => checks.Count == 1);
        Assert.Equal(start.AddMinutes(30), Assert.Single(checks));
        byte[] recovered = Capture(FiveRice);
        now = start.AddMinutes(30).AddSeconds(-1);
        for (int i = 0; i < 5; i++) await Tick(recovered);
        Assert.Equal(1, Volatile.Read(ref starts));
        Assert.Empty(device.Presses);

        now = start.AddMinutes(30);
        // Selection and sweep each require a new full-screen read before the tap.
        long beforeSelection = ocr.Submissions;
        await Until(recovered, () => Volatile.Read(ref device.UpCount) >= 1);
        var stage = Assert.Single(device.Presses);
        Assert.InRange(stage.X, 694, 701);
        Assert.Equal(262, stage.Y);
        Assert.Equal(1, ocr.Submissions - beforeSelection);

        await Until(recovered, () => Volatile.Read(ref device.UpCount) >= 2);
        var expected = new[] { stage, new ScreenPoint(895, 649) };
        Assert.Equal(expected, device.Presses);
        Assert.Equal(2, ocr.Submissions - beforeSelection);
        await Until(Capture(NoRice), () => checks.Count == 2);
        Assert.Equal(2, Volatile.Read(ref starts));
        Assert.Equal(start.AddMinutes(nextMinutes), checks.Last());
        Assert.Equal(expected, device.Presses);

        static byte[] Capture(string name)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, name));
            return SimulationReplay.ToCapture(image);
        }

        async Task Until(byte[] pixels, Func<bool> done)
        {
            long until = Qpc.Now + Qpc.Milliseconds(9000);
            while (!done() && Qpc.Now < until) await Tick(pixels);
            Assert.True(done(), $"启动 {starts} 次，已复查 {checks.Count} 次，触点 {string.Join(", ", device.Presses)}");
        }

        async Task Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            daily.Recognize(frame, pixels);
            daily.Decide(frame, touch);
            await Task.Delay(25);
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

    private sealed class LocalReplayAttribute : TheoryAttribute
    {
        public LocalReplayAttribute(params string[] extra)
        {
            string[] files = [FourRice, NoRice, .. extra, "assets/daily-cleanup/trial.png", "assets/ocr/ppocrv6-small/det.onnx"];
            if (Root is not { } root || files.Any(file => !File.Exists(Path.Combine(root, file))))
                Skip = "需要 185 的忍村试炼饭团不足实拍、试炼和识别素材。";
        }
    }
}
