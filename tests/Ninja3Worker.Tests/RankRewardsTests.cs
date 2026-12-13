using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RankRewardsTests
{
    [Fact]
    public void PreviewWaitsForMultipleReadsAndForContentsToSettle()
    {
        var recovery = new RankRewards.PreviewRecovery();
        Assert.False(recovery.CanReturn(0));
        Assert.False(recovery.CanReturn(Qpc.Milliseconds(500)));
        Assert.False(recovery.CanReturn(Qpc.Milliseconds(1000)));
        Assert.True(recovery.CanReturn(Qpc.Milliseconds(2500)));
        recovery.MarkReturned();
        Assert.False(recovery.CanReturn(Qpc.Milliseconds(4000)));
    }

    [Fact]
    public void RecognizedContentsOrANewSceneDiscardPreviousMisses()
    {
        var recovery = new RankRewards.PreviewRecovery();
        Assert.False(recovery.CanReturn(0));
        Assert.False(recovery.CanReturn(Qpc.Milliseconds(1000)));
        recovery.Reset();
        Assert.False(recovery.CanReturn(Qpc.Milliseconds(3000)));
        Assert.False(recovery.CanReturn(Qpc.Milliseconds(5700)));
        Assert.True(recovery.CanReturn(Qpc.Milliseconds(5800)));
    }

    [LocalPreviewReplay]
    public async Task LoadingPreviewWaitsBeforeReturningAndDoesNotSubmitOcr()
    {
        using var title = Cv2.ImRead(PreviewTemplate!);
        // A synthetic loading frame using the locally installed preview header.
        using var frame = new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black);
        using var header = frame[new Rect(125, 2, title.Width, title.Height)];
        title.CopyTo(header);
        byte[] pixels = SimulationReplay.ToCapture(frame);
        string assets = Path.GetDirectoryName(Path.GetDirectoryName(PreviewTemplate!))!;
        using var reader = new GameScreenReader(assets, freeAttempts: true);
        Assert.Equal(GameScene.RankPreview, reader.ReadBgr(new(1, 1, Qpc.Now), frame).Scene);

        await using var ocr = new OcrQueue(simulatedDelayMs: 5);
        using var activity = new RankRewards(assets, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        long start = Qpc.Now;
        while (Qpc.Now - start < Qpc.Milliseconds(650))
        {
            Tick();
            await Task.Delay(28);
        }
        Assert.Equal(0, ocr.Submissions);
        Assert.Empty(device.Presses);

        while (device.Presses.IsEmpty && Qpc.Now - start < Qpc.Milliseconds(5000))
        {
            Tick();
            await Task.Delay(28);
        }
        Assert.Equal(new ScreenPoint(75, 50), Assert.Single(device.Presses));
        Assert.False(activity.Completion.IsCompleted);

        void Tick()
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            activity.Recognize(stamp, pixels);
            activity.Decide(stamp, touch);
        }
    }

    [Fact]
    public void DailyClaimMustBeInsideVerifiedHeadingsAndSpanTheActionColumn()
    {
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Scalar green = new(166, 207, 45, 255);
        Cv2.Rectangle(rgba, new Rect(1068, 580, 151, 68), green, -1); // Mainline.
        Cv2.Rectangle(rgba, new Rect(1080, 300, 16, 63), green, -1); // Only one strip.
        Assert.Null(RankRewards.ClaimableDailyButton(rgba, 260, 548));
        Cv2.Rectangle(rgba, new Rect(1066, 365, 155, 68), green, -1);
        Assert.Equal(new ScreenPoint(1145, 413), RankRewards.ClaimableDailyButton(rgba, 260, 548));
    }

    [LocalRankTasksReplay]
    public async Task LiveClaimableDailyRowsArePressedOnceOnAFreshFrame()
    {
        string root = FindRepository()!;
        string assets = Path.Combine(root, "assets");
        using var before = Cv2.ImRead(Path.Combine(root, ClaimableRankFrame));
        using var after = Cv2.ImRead(Path.Combine(root, "tests/fixtures/evidence/2026-12-09/rank-exit-152/recheck-103826.png"));
        byte[][] frames = [SimulationReplay.ToCapture(before), SimulationReplay.ToCapture(after)];
        using var reader = new GameScreenReader(assets, freeAttempts: true);
        Assert.Equal(GameScene.RankTasks, reader.ReadBgr(new(1, 1, Qpc.Now), before).Scene);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var policy = new RankRewards(assets, ocr);
        await touch.Initialized;
        for (int i = 0; i < 155 && device.Presses.IsEmpty; i++)
        {
            Assert.True(touch.TryStamp(100 + i, out var current));
            policy.Recognize(current, frames[i % frames.Length]);
            policy.Decide(current, touch);
            await Task.Delay(25);
        }
        ScreenPoint first = Assert.Single(device.Presses);
        Assert.InRange(first.X, 1065, 1220);
        Assert.InRange(first.Y, 282, 449);
        Assert.False(policy.Completion.IsCompleted);
        Assert.Equal(0, ocr.Submissions);
    }

    [LocalRankTasksReplay]
    public void RealBlueRowsAndBoundariesAllowPreviewButABlankPanelDoesNot()
    {
        var root = FindRepository()!;
        using var image = Cv2.ImRead(Path.Combine(root, "tests/fixtures/evidence/2026-12-01/bounty-invitation/rank-before.png"));
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var vision = new RankRewards.RankTaskVision(Path.Combine(root, "assets"));
        var status = vision.Read(rgba);
        Assert.True(status is { Claim: null, AllRowsSettled: true, CurrentTier: not null });
        Cv2.Rectangle(rgba, new Rect(1077, 280, 140, 166), Scalar.Black, -1);
        Assert.True(vision.Read(rgba) is { Claim: null, AllRowsSettled: false });
    }

    [LocalCurrentRankReplay]
    public void CurrentRankScrollIsNotTheTaskListWhileOpeningOrAfterOpening()
    {
        string root = FindRepository()!;
        string frames = Path.Combine(root, "tests/fixtures/evidence/2026-12-10/rank-weekly-152");
        using var reader = new GameScreenReader(Path.Combine(root, "assets"), freeAttempts: true);
        Check("rank-tasks", GameScene.RankPreview);
        Check("current-tier-settled", GameScene.RankPreview);
        Check("next-tier-settled", GameScene.RankTasks);
        Check("overview-settled", GameScene.RankPreview);
        void Check(string name, GameScene expected)
        {
            using var bgr = Cv2.ImRead(Path.Combine(frames, name + ".png"));
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            var result = reader.ReadRankRewards(new(1, 1, Qpc.Now), rgba);
            Assert.Equal(expected, result.Scene);
        }
    }
    [LocalCurrentRankReplay]
    public async Task WeeklyCheckReachesTheExpandedScrollAfterTheDailyRowsAreSettled()
    {
        string root = FindRepository()!;
        string frames = Path.Combine(root, "tests/fixtures/evidence/2026-12-10/rank-weekly-152");
        string assets = Path.Combine(root, "assets");
        await using var ocr = new OcrQueue(assets);
        using var policy = new RankRewards(assets, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        byte[] tasks = Capture("next-tier-settled"), loading = Capture("rank-tasks"), ready = Capture("current-tier-settled");

        Tick(tasks);
        Tick(tasks);
        Assert.True(device.Entered.Wait(500), "The script did not open the visually verified current-rank scroll.");
        Assert.InRange(device.LastPoint.X, 30, 220);
        Assert.InRange(device.LastPoint.Y, 657, 710);
        Tick(loading);
        Tick(loading);
        Assert.Equal(0, ocr.Submissions);
        Assert.False(policy.Completion.IsCompleted);
        Assert.Equal(1, device.DownCount);

        for (int i = 0; i < 45 && !policy.Completion.IsCompleted; i++)
        {
            await Task.Delay(100);
            Tick(ready);
        }
        Assert.True(policy.Completion.IsCompletedSuccessfully, "The expanded current-rank page did not confirm the weekly state.");
        Assert.Equal(1, device.DownCount);

        byte[] Capture(string name)
        {
            using var bgr = Cv2.ImRead(Path.Combine(frames, name + ".png"));
            return SimulationReplay.ToCapture(bgr);
        }
        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            policy.Recognize(stamp, pixels);
            policy.Decide(stamp, touch);
        }
    }
    [Local185RankReplay]
    public async Task AlternateRankBorderChecksWeeklyRewardWithoutReopeningTheScroll()
    {
        string root = FindRepository()!;
        string assets = Path.Combine(root, "assets");
        string frames = Path.Combine(root, "tests/fixtures/evidence/2026-12-10/rank-weekly-152");
        using var bgr = Cv2.ImRead(Path.Combine(root, AlternateBorderFrame));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(assets, freeAttempts: true);
        var stamp = new FrameStamp(1, 1, Qpc.Now);
        Assert.Equal(GameScene.RankPreview, reader.ReadRankRewards(stamp, rgba).Scene);
        Assert.True(RankRewards.IsExpandedPreview(reader, rgba));
        using var blank = rgba.Clone();
        Cv2.Rectangle(blank, new Rect(975, 346, 90, 62), Scalar.Black, -1);
        reader.ReadRankRewards(stamp, blank);
        Assert.False(RankRewards.IsExpandedPreview(reader, blank));

        await using var ocr = new OcrQueue(assets);
        using var policy = new RankRewards(assets, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var tasks = Cv2.ImRead(Path.Combine(frames, "next-tier-settled.png"));
        long seq = 0;
        byte[] taskPixels = SimulationReplay.ToCapture(tasks), weeklyPixels = SimulationReplay.ToCapture(bgr);
        Tick(taskPixels);
        Tick(taskPixels);
        Assert.True(device.Entered.Wait(500));
        for (int i = 0; i < 65 && !policy.Completion.IsCompleted; i++)
        {
            await Task.Delay(100);
            Tick(weeklyPixels);
        }
        Assert.True(policy.Completion.IsCompletedSuccessfully,
            "The alternate-rank scroll reopened or did not verify the weekly entry.");
        Assert.Equal(1, device.DownCount);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var fresh));
            policy.Recognize(fresh, pixels);
            policy.Decide(fresh, touch);
        }
    }

    [Local185RankReplay]
    public async Task AlternatingRankPagesCannotResetTheTotalBudget()
    {
        string root = FindRepository()!;
        string assets = Path.Combine(root, "assets");
        using var bgr = Cv2.ImRead(Path.Combine(root, AlternateBorderFrame));
        using var dark = new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black);
        byte[][] pixels = [SimulationReplay.ToCapture(bgr), SimulationReplay.ToCapture(dark)];
        long now = Qpc.Now;
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var policy = new RankRewards(assets, ocr, () => now);
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        for (int i = 0; i <= 10; i++)
        {
            Assert.True(touch.TryStamp(i + 1, out var current));
            policy.Recognize(current, pixels[i % 2]);
            policy.Decide(current, touch);
            if (i < 10) Assert.False(policy.Completion.IsCompleted);
            now += Qpc.Milliseconds(9000);
        }
        Assert.Contains("90 秒", (await Assert.ThrowsAsync<InvalidOperationException>(() => policy.Completion)).Message);
    }

    private const string AlternateBorderFrame = "tests/fixtures/evidence/2026-12-11/rank-preview-185/expanded-settled.png";

    private sealed class Local185RankReplayAttribute : FactAttribute
    {
        public Local185RankReplayAttribute()
        {
            if (FindRepository() is not { } root || !File.Exists(Path.Combine(root, AlternateBorderFrame)) ||
                !File.Exists(Path.Combine(root, "tests/fixtures/evidence/2026-12-10/rank-weekly-152/next-tier-settled.png")))
                Skip = "需要本地 185 和 152 忍阶实拍。";
        }
    }

    private sealed class LocalCurrentRankReplayAttribute : FactAttribute
    {
        public LocalCurrentRankReplayAttribute()
        {
            string? root = FindRepository();
            if (root is null || new[] { "rank-tasks", "current-tier-settled", "next-tier-settled", "overview-settled" }
                .Any(name => !File.Exists(Path.Combine(root, "tests/fixtures/evidence/2026-12-10/rank-weekly-152", name + ".png"))))
                Skip = "需要 152 忍阶实拍。";
        }
    }
    private const string ClaimableRankFrame = "tests/fixtures/evidence/2026-12-09/rank-exit-152/live-101329.png";

    private static string? FindRepository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
        return null;
    }

    private sealed class LocalRankTasksReplayAttribute : FactAttribute
    {
        public LocalRankTasksReplayAttribute()
        {
            if (FindRepository() is not { } root || !File.Exists(Path.Combine(root, ClaimableRankFrame)) ||
                !File.Exists(Path.Combine(root, "tests/fixtures/evidence/2026-12-09/rank-exit-152/recheck-103826.png")) ||
                !File.Exists(Path.Combine(root, "tests/fixtures/evidence/2026-12-01/bounty-invitation/rank-before.png")) ||
                !File.Exists(Path.Combine(root, "assets/daily-cleanup/rank-daily-heading.png")))
                Skip = "需要 152 实拍忍阶页与本地识别资源。";
        }
    }

    private static string? PreviewTemplate
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string template = Path.Combine(dir.FullName, "assets", "daily-cleanup", "rank-preview.png");
                if (File.Exists(template)) return template;
            }
            return null;
        }
    }

    private sealed class LocalPreviewReplayAttribute : FactAttribute
    {
        public LocalPreviewReplayAttribute()
        {
            if (PreviewTemplate is null) Skip = "需要本地忍阶预览标题模板。";
        }
    }
}
