using System.Collections.Concurrent;
using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class SquadEntryRecoveryTests
{
    private const string Root = "tests/fixtures/evidence/2026-12-08/task-entry/";
    private const string Home = "tests/fixtures/evidence/2026-11-29/ocr-static/04-home.png";
    private const string Old = "tests/fixtures/evidence/2026-12-05/weekend-brawl-squad/";

    [Fact]
    public void AlternateLayoutRequiresBackTitleAndBothFooterControls()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Paint(new(24, 20, 44, 11), Scalar.White);
        Paint(new(103, 8, 199, 11), Scalar.White);
        Paint(new(300, 653, 130, 40), new(104, 168, 251, 255));
        Paint(new(804, 656, 162, 39), new(104, 168, 251, 255));
        Paint(new(1037, 653, 200, 39), new(247, 215, 88, 255));
        Assert.Equal(new ScreenPoint(45, 35), BountySquadSelection.RecoveryPoint(frame));
        Paint(new(804, 656, 162, 39), Scalar.Black);
        Assert.Null(BountySquadSelection.RecoveryPoint(frame));

        void Paint(Rect area, Scalar color) => Cv2.Rectangle(frame, area, color, -1);
    }

    [LocalReplay]
    public async Task OrphanedSquadPageReturnsHomeBeforeAnotherTaskStarts()
    {
        using var frame = Load(Root + "185-2.png");
        using var home = Load(Home);
        using var oldPreview = Load(Old + "ten-preview-live.png");
        using var prompt = Load(Old + "ten-confirm-live.png");
        using var list = Load(Old + "list-ten.png");
        Assert.Equal(new ScreenPoint(45, 35), Recovery(frame));
        Assert.Equal(new ScreenPoint(45, 35), Recovery(oldPreview));
        Assert.Equal(new ScreenPoint(457, 612), Recovery(list));
        Assert.Null(Recovery(prompt)); // Never allow backdrop controls to click through a confirmation.
        Assert.Null(Recovery(home));

        using var navigation = new TaskMenuNavigation(Assets);
        var statuses = new ConcurrentQueue<string>();
        using var daily = new DailySequence(statuses.Enqueue, navigation: navigation);
        bool started = false;
        daily.Add("邮件奖励", () => { started = true; return null; });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        byte[] blocked = SimulationReplay.ToCapture(frame), ready = SimulationReplay.ToCapture(home);
        Tick(blocked);
        Assert.Equal("页面=SquadDeployment，可验证退出=有，邀请=无", navigation.EntryDiagnostic);
        Assert.False(started);
        Tick(blocked);
        Assert.True(await WaitFor(() => device.Presses.Count > 0));
        Assert.Equal(new ScreenPoint(45, 35), Assert.Single(device.Presses));
        Assert.False(started);
        Assert.True(await WaitFor(() => device.UpCount > 0));
        for (int i = 0; i < 20 && !daily.Completion.IsCompleted; ++i)
        {
            Tick(ready);
            await Task.Delay(20);
        }
        await daily.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(started);
        Assert.Single(device.Presses);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            daily.Recognize(stamp, pixels);
            daily.Decide(stamp, touch);
        }
    }

    [LocalReplay]
    public async Task OpenStageSelectsSchemeListOnTheNewLayoutWithoutOcr()
    {
        using var frame = Load(Root + "185-2.png");
        using var rgba = frame.CvtColor(ColorConversionCodes.BGR2RGBA);
        await using var ocr = new OcrQueue(simulatedDelayMs: 2);
        using var selection = new BountySquadSelection(2, ocr, fromHome: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var stamp));
        selection.Begin();
        selection.Observe(stamp, rgba);
        Assert.True(selection.Update(new(stamp, GameScene.Unknown), touch));
        Assert.True(await WaitFor(() => device.Presses.Count > 0));
        Assert.Equal(new ScreenPoint(360, 680), Assert.Single(device.Presses));
        Assert.Equal(0, ocr.Submissions);
        Assert.False(selection.Confirmed);
    }

    [LocalReplay]
    public async Task OrphanedEquipPromptCancelsOnlyAfterVerifyingTheQuestion()
    {
        using var frame = Load(Old + "ten-confirm-live.png");
        using var erased = frame.Clone();
        Cv2.Rectangle(erased, new Rect(449, 350, 380, 60), new Scalar(33, 13, 13), -1);
        await using var ocr = new OcrQueue(Assets);
        using var navigation = new TaskMenuNavigation(Assets, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        byte[] unknownPrompt = SimulationReplay.ToCapture(erased), knownPrompt = SimulationReplay.ToCapture(frame);
        for (int i = 0; i < 12; ++i)
        {
            Tick(unknownPrompt);
            await Task.Delay(45);
        }
        Assert.Empty(device.Presses);
        Assert.True(ocr.Submissions > 0);
        for (int i = 0; i < 100 && device.Presses.IsEmpty; ++i)
        {
            Tick(knownPrompt);
            await Task.Delay(45);
        }
        Assert.Equal(new ScreenPoint(470, 530), Assert.Single(device.Presses));

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            navigation.Recognize(stamp, pixels);
            Assert.True(navigation.ReturnToHome(stamp, touch));
        }
    }

    private static async Task<bool> WaitFor(Func<bool> done)
    {
        for (int i = 0; i < 100 && !done(); ++i) await Task.Delay(10);
        return done();
    }

    private static ScreenPoint? Recovery(Mat image)
    {
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        return BountySquadSelection.RecoveryPoint(rgba);
    }

    private static Mat Load(string path) => Cv2.ImRead(Path.Combine(Repository!.FullName, path));
    private static string Assets => Path.Combine(Repository!.FullName, "assets");

    private static DirectoryInfo? Repository
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir;
            return null;
        }
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Repository is null || new[] { Root + "185-2.png", Home, Old + "ten-preview-live.png",
                Old + "ten-confirm-live.png", Old + "list-ten.png" }.Any(path => !File.Exists(Path.Combine(Repository.FullName, path))) ||
                !File.Exists(Path.Combine(Assets, "ocr/ppocrv6-small/rec.onnx")))
                Skip = "需要本地小队搭配实拍帧和当前源码资源。";
        }
    }
}
