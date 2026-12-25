using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class HouseRecoveryTests : IDisposable
{
    private readonly DirectoryInfo storage = Directory.CreateTempSubdirectory("Ninja3-House-");
    private DailyProgress Progress(int index = 1) => new(storage.FullName, index, storage.FullName);
    public void Dispose() => storage.Delete(true);

    [LocalHouse]
    public void PurchaseAndTrainingPromptsHaveDifferentActions()
    {
        using var reader = new GameScreenReader(Assets, house: true);
        int sequence = 0;
        GameScreen Read(Mat image) => reader.ReadBgr(new(++sequence, 1, Qpc.Now), image);
        foreach (string name in new[] { "before", "trigger", "after" })
        {
            using var image = Load(name);
            var screen = Read(image);
            Assert.Equal(GameScene.HouseRiceShortage, screen.Scene);
            Assert.Equal(new ScreenPoint(469, 529), screen.Back);
            Assert.Null(screen.ConfirmResult);
            using var text = new Mat(image, new Rect(468, 351, 348, 40));
            text.SetTo(Scalar.Black);
            Assert.NotEqual(GameScene.HouseRiceShortage, Read(image).Scene);
        }
        using var fee = Load("after-start");
        Assert.Equal(GameScene.HouseTrainingFee, Read(fee).Scene);
        using var digit = new Mat(fee, new Rect(601, 355, 14, 27));
        digit.SetTo(Scalar.Black);
        Assert.NotEqual(GameScene.HouseTrainingFee, Read(fee).Scene);
        using var house = Load("after-cancel");
        Assert.NotNull(Read(house).ClaimTraining);
        using var idle = Load("return");
        Assert.Equal(new ScreenPoint(320, 650), Read(idle).Entry);
        using var picker = Load("picker-new");
        Assert.Equal(GameScene.HousePicker, Read(picker).Scene);
    }

    [Fact]
    public void SweepCannotSpendTheLastRiceJustBeforeTheReserveWindow()
    {
        var lastSweep = new DateTimeOffset(2026, 12, 24, 13, 32, 17, TimeSpan.FromHours(8));
        var finish = lastSweep.AddMinutes(156).AddSeconds(45);
        Assert.Equal(1, VillageSweep.FoodReserve(finish, lastSweep));
        Assert.True(VillageSweep.EarliestSweep(5, finish, lastSweep) > lastSweep);
        Assert.Equal(lastSweep, VillageSweep.EarliestSweep(6, finish, lastSweep));
    }

    [LocalHouse]
    public void SimilarPortraitAndChangedSelectionDoNotAuthorizeTraining()
    {
        using var badge = Rgba("after-cancel");
        byte[] face = HousePortrait.Capture(badge)!;
        using var similar = Rgba("picker-other");
        using var original = Rgba("picker-verified");
        using var card = Rgba("picker-right-skipped");
        using var fee = Rgba("after-start");
        using var unrelated = Rgba("return");
        Assert.False(HousePortrait.Same(face, HousePortrait.Capture(unrelated)));
        Assert.Null(HousePortrait.FindInPicker(similar, face, true));
        Assert.Null(HousePortrait.FindInPicker(similar, face, false));
        Assert.Null(HousePortrait.FindInPicker(card, face, true));
        Assert.InRange(HousePortrait.FindInPicker(card, face, false)!.Value.X, 330, 350);
        Assert.NotNull(HousePortrait.FindInPicker(original, face, true));
        Assert.NotNull(HousePortrait.FindInPicker(fee, face, true));
        using var target = new Mat(fee, new Rect(268, 570, 142, 117));
        target.SetTo(Scalar.Black);
        Assert.Null(HousePortrait.FindInPicker(fee, face, true));
    }

    [LocalHouse]
    public async Task CancellationRestartReselectOriginalAndVerifyNewCountdown()
    {
        var expired = DateTimeOffset.UtcNow.AddMinutes(-2);
        Progress().ConfirmHouseDeadline(expired);
        await using var ocr = new OcrQueue(Assets);
        using (var shortage = Activities.HouseTraining.Factory(Assets, ocr, Progress()))
        {
            var start = DateTimeOffset.UtcNow;
            var cancel = await Run(shortage, "trigger", "after-cancel");
            Assert.Equal([new ScreenPoint(469, 529)], cancel);
            Assert.Contains("饭团不足", shortage.RetryReason);
            Assert.InRange(await shortage.Completion, start.AddMinutes(15), DateTimeOffset.UtcNow.AddMinutes(15));
            Assert.Equal(expired, Progress().ReadHouseDeadline(DateTimeOffset.UtcNow));
            Assert.Equal(shortage.Completion.Result, Progress().ReadHouseProgress()?.RetryAt);
            Assert.Null(Progress(0).ReadHouseProgress());
        }

        using var retry = Activities.HouseTraining.Factory(Assets, ocr, Progress());
        var actions = await Run(retry, "return", "picker-new", "picker-right-skipped", "picker-verified",
            "after-start", "trained");
        Assert.Equal(new ScreenPoint(320, 650), actions[0]);
        Assert.Contains(new ScreenPoint(823, 635), actions);
        Assert.InRange(actions[^3].X, 330, 350);
        Assert.Equal(new ScreenPoint(1103, 667), actions[^2]);
        Assert.Equal(new ScreenPoint(809, 529), actions[^1]);
        Assert.Null(retry.RetryReason);
        Assert.True(await retry.Completion > DateTimeOffset.UtcNow.AddHours(22));
        Progress().ConfirmHouseDeadline(await retry.Completion);
        Assert.Null(Progress().ReadHouseProgress()!.RetryAt);
        Assert.Equal(await retry.Completion, Progress().ReadHouseDeadline(DateTimeOffset.UtcNow));
    }

    [LocalHouse]
    public async Task ASecondShortageStillKeepsTheOriginalNinjaAndLeavesThePicker()
    {
        using var badge = Rgba("after-cancel");
        var face = HousePortrait.Capture(badge)!;
        Progress().RecordHouseProgress(new(1, face, DateTimeOffset.UtcNow, "测试角色"));
        await using var ocr = new OcrQueue(Assets);
        using var policy = Activities.HouseTraining.Factory(Assets, ocr, Progress());
        var presses = await Run(policy, "after-cancel", "trigger", "reopen", "after-cancel");
        Assert.Equal([new ScreenPoint(320, 650), new(469, 529), new(1014, 397)], presses);
        var stored = Progress().ReadHouseProgress()!;
        Assert.Equal(face, stored.Portrait);
        Assert.Equal("测试角色", stored.Character);
        Assert.Equal(await policy.Completion, stored.RetryAt);
        Assert.Null(Progress().ReadHouseDeadline(DateTimeOffset.UtcNow));
    }

    private static async Task<ScreenPoint[]> Run(IHouseActivity policy, params string[] names)
    {
        var device = new MockTouch { ExpireOnce = names.Contains("after-start") ? [new(1103, 667), new(809, 529)] : [] };
        using var touch = new TouchLoop(device);
        var frames = names.Select(name =>
        {
            using var image = Load(name);
            return SimulationReplay.ToCapture(image);
        }).ToArray();
        using var loop = new FrameLoop(new Pages(frames, device), policy, touch);
        long end = Qpc.Now + Qpc.Milliseconds(20000);
        while (!policy.Completion.IsCompleted && loop.Fault is null && Qpc.Now < end)
            await Task.Delay(30);
        Assert.Null(loop.Fault);
        Assert.True(policy.Completion.IsCompleted, $"未完成，已按下 {string.Join(", ", device.Presses)}");
        Assert.Empty(device.ExpireOnce!);
        await policy.Completion;
        return device.Presses.ToArray();
    }

    private sealed class Pages(byte[][] frames, MockTouch device) : IFrameSource
    {
        public void Capture(Span<byte> pixels) =>
            frames[Math.Min(Volatile.Read(ref device.UpCount), frames.Length - 1)].AsSpan().CopyTo(pixels);
    }

    private static string Root => FindRoot(new DirectoryInfo(AppContext.BaseDirectory));
    private static string FindRoot(DirectoryInfo? dir)
    {
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? "";
    }
    private static string Assets => Path.Combine(Root, "assets");
    private static string Frames => Path.Combine(Root, "tests/fixtures/runtime/house-food-20261224");
    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Frames, name + ".png"));
    private static Mat Rgba(string name)
    {
        using var bgr = Load(name);
        return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
    }

    private sealed class LocalHouseAttribute : FactAttribute
    {
        public LocalHouseAttribute()
        {
            if (!File.Exists(Path.Combine(Assets, "ocr/ppocrv6-small/rec.onnx")) ||
                !File.Exists(Path.Combine(Frames, "trigger.png")))
                Skip = "需要小屋饭团不足实拍、模板和 OCR 模型。";
        }
    }
}
