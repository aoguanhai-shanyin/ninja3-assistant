using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendRotationLiveCardTests
{
    private const string Options = "multiplayer=unlimited,samescreen=25,oni=daily,brawl=unlimited";
    private const string Race = "2026-12-19/weekend-185/race-open-card.png";
    private const string Guide = "2026-12-19/weekend-185/race-first-guide.png";
    private const string SameScreen = "2026-12-13/daily-exploration/121119-152-rank-hall-scroll.png";
    private const string Brawl = "2026-12-05/weekend-brawl-152-live/hall.png";
    private const string Oni = "2026-11-29/ocr-static/13-hall-next.png";

    [LocalCard(Race)]
    public Task CurrentMultiplayerCardUsesItsOwnGoal() => Dispatch(Race, "multiplayer", "unlimited");

    [LocalCard(SameScreen)]
    public Task SameScreenCardAtTheRightEdgeUsesItsOwnGoal() => Dispatch(SameScreen, "samescreen", "25");

    [LocalCard(Brawl)]
    public Task PreviousBrawlCardUsesTheSameConfiguration() => Dispatch(Brawl, "brawl", "unlimited");

    [LocalCard(Oni)]
    public Task OpenOniCardUsesItsDailyGoal() => Dispatch(Oni, "oni", "daily");

    [LocalCard(Guide)]
    public Task RetryingInsideTheGuideHandsControlToMultiplayer() => Dispatch(Guide, "multiplayer", "unlimited");

    private static async Task Dispatch(string file, string expected, string goal)
    {
        using var image = Cv2.ImRead(Path.Combine(Root!, "tests/fixtures/evidence", file));
        var pixels = SimulationReplay.ToCapture(image);
        string assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(assets);
        var starts = new List<(string Id, string Goal)>();
        var child = new Child();
        using var rotation = new WeekendRotation(assets, ocr, WeekendRotation.ParseOptions(Options), (id, mode) =>
        {
            starts.Add((id, mode));
            return Task.FromResult(new DailySequence.Entry(child, child, child.Done.Task, () => { }));
        }, _ => { }, () => new(2026, 12, 19, 11, 0, 0, TimeSpan.FromHours(8)));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0, end = Qpc.Now + Qpc.Milliseconds(12000);
        while (!rotation.Completion.IsCompleted && Qpc.Now < end)
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            rotation.Recognize(frame, pixels);
            rotation.Decide(frame, touch);
            Assert.Empty(device.Presses);
            await Task.Delay(40);
        }
        Assert.True(rotation.Completion.IsCompletedSuccessfully, $"未交接给 {expected}");
        Assert.Equal((expected, goal), Assert.Single(starts));
        Assert.True(child.Done.Task.IsCompletedSuccessfully);
        Assert.Null(rotation.RecheckAt);
        Assert.Empty(device.Presses);
    }

    [Fact]
    public void SyntheticTitlesNeedOneOpenCardWithItsOwnUnambiguousFooter()
    {
        var options = WeekendRotation.ParseOptions(Options);
        OcrQueue.Word same = new("同屏竞速", 1000, 135, 234, 85), oni = new("讨伐鬼族", 647, 135, 234, 85);
        OcrQueue.Word open = new("活动开启中", 1060, 640, 175, 33), closed = new("开启倒计时", 1060, 640, 175, 33);
        OcrQueue.Word other = new("5小时后结束", 680, 640, 175, 33);
        using var image = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        // Synthetic contrast inside each word keeps the production glyph-stability check active.
        foreach (var word in new[] { same, oni, open, other })
            Cv2.Rectangle(image, new Rect(word.X, word.Y, word.Width, word.Height), Scalar.White, 3);
        Assert.Equal(("samescreen", "同屏竞速", true), Read(same, open));
        Assert.Equal("25", options["samescreen"]);
        Assert.Equal(("samescreen", "同屏竞速", false), Read(same, closed));
        Assert.Equal(("oni", "讨伐鬼族", true), Read(same, closed, oni, other));
        Assert.Null(Read(same, other));
        Assert.Null(Read(same, open, closed));
        Assert.Null(Read(same, open, oni, other));

        (string, string, bool)? Read(params OcrQueue.Word[] words) => WeekendRotation.ReadHall(words, image, image);
    }

    private sealed class Child : IFramePolicy, IActivityCheckpoint, IDisposable
    {
        private FrameStamp? recognized;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CanYield => true;
        public bool Parked => false;
        public bool IsExtra => false;
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) => recognized = stamp;
        public void Decide(FrameStamp stamp, TouchLoop touch)
        {
            Assert.Equal(stamp, recognized);
            Done.SetResult();
        }
        public void ReturnToHome() { }
        public void Resume() { }
        public void Dispose() { }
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

    private sealed class LocalCardAttribute : FactAttribute
    {
        public LocalCardAttribute(string file)
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, "tests/fixtures/evidence", file)) ||
                !File.Exists(Path.Combine(root, "assets/daily-cleanup/rank.png")) ||
                !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")))
                Skip = $"需要 {file}、导航素材和 OCR 模型。";
        }
    }
}
