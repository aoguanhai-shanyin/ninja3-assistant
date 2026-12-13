using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RankRewards(string assets, OcrQueue ocr, Func<long>? clock = null) : IActivity
{
    public static IActivity Create(string assets, OcrQueue ocr) =>
        new RankRewards(assets, ocr);

    private readonly GameScreenReader reader = new(assets, freeAttempts: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene priorScene;
    private long generation;
    private long nextAction;
    private long sceneSince;
    private long? startedAt;
    private FrameStamp? request;
    private (Task<bool> Receipt, bool IsScroll, bool ReturnsPreview)? input;
    private int scrolls;
    private RankTaskVision? dailyVision;
    private bool dailyChecked;
    private bool weeklyChecked;
    private readonly PreviewRecovery previewRecovery = new();
    private string blockedAt = "等待进入忍阶页面";

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        screen = reader.ReadRankRewards(stamp, rgba);
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted)
            return;
        long now = clock?.Invoke() ?? Qpc.Now;
        startedAt ??= now;
        // A back/reopen loop changes scenes without making daily or weekly progress.
        if (now - startedAt.Value >= Qpc.Milliseconds(90_000))
        {
            completion.TrySetException(new InvalidOperationException(
                $"忍阶奖励在 90 秒内未完成核对：{blockedAt}（页面 {screen.Scene}）。"));
            return;
        }
        if (input is { } sentInput && sentInput.Receipt.IsCompleted)
        {
            input = null;
            if (sentInput.Receipt.IsCompletedSuccessfully && sentInput.Receipt.Result)
            {
                if (sentInput.IsScroll) scrolls++;
                if (sentInput.ReturnsPreview) previewRecovery.MarkReturned();
            }
            else nextAction = now; // A missed dispatch does not consume a scroll or a recovery.
        }
        if (stamp.Generation != generation)
        {
            generation = stamp.Generation;
            request = null;
            sceneSince = now;
            previewRecovery.Reset();
        }
        if (screen.Scene != priorScene)
        {
            priorScene = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - sceneSince > Qpc.Milliseconds(35_000))
        {
            completion.TrySetException(new InvalidOperationException(
                $"未确认忍阶奖励：{blockedAt}（页面 {screen.Scene}，每日已核对：{(dailyChecked ? "是" : "否")}，" +
                $"每周已核对：{(weeklyChecked ? "是" : "否")}）。"));
            return;
        }
        if (input is not null || now < nextAction)
            return;
        if (screen.Scene is not (GameScene.RankTasks or GameScene.RankPreview))
            blockedAt = "等待主页入口、忍阶页面或领奖弹窗结束";
        if (screen.Find(GameControl.OpenNinjaRank) is { } rank && Tap(rank) ||
            screen.Is(GameScene.Reward) && screen.ConfirmResult is { } confirm && Tap(confirm) ||
            screen.Scene is not (GameScene.RankTasks or GameScene.RankPreview or GameScene.Home or GameScene.Reward) &&
            screen.Back is { } back && Tap(back))
            return;
        if (screen.Scene is not (GameScene.RankTasks or GameScene.RankPreview))
            return;

        if (screen.Is(GameScene.RankTasks))
        {
            blockedAt = "等待图像确认每日任务区和可领取状态";
            dailyVision ??= new(assets);
            if (!dailyVision.AssetsReady)
            {
                completion.TrySetException(new InvalidOperationException("缺少忍阶任务固定图模板。"));
                return;
            }
            if (dailyVision.Read(rgba) is { } panel)
            {
                if (panel.Claim is { } claim) Tap(claim);
                else if (panel.AllRowsSettled)
                {
                    dailyChecked = true;
                    if (weeklyChecked) completion.TrySetResult();
                    else if (panel.CurrentTier is { } tier) Tap(tier);
                }
            }
            else TryScroll();
            return;
        }

        // The current-rank scroll shares the task page's left title. The right
        // corner distinguishes the pages even while the scroll is still opening.
        if (!reader.IsCurrentRankPreview() || !IsExpandedPreview(reader, rgba))
        {
            blockedAt = "等待当前忍阶卷轴展开";
            if (previewRecovery.CanReturn(now) && screen.Back is { } previous)
                Tap(previous, returnsPreview: true);
            return;
        }
        previewRecovery.Reset();
        blockedAt = "卷轴已展开，等待核对周奖";
        if (weeklyChecked)
        {
            if (dailyChecked) completion.TrySetResult();
            else if (reader.RankPreviewNext() is { } next) Tap(next);
            return;
        }
        // Only the reward band is read until real claimable-state fixtures are available.
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(stamp, item => request == item.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 800))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is { } verified && Act(verified.Words))
            return;
        if (request is null)
        {
            bgra.CopyTo(evidence);
            ocr.Submit(stamp, "rank-weekly", bgra, new Rect(590, 335, 550, 190));
            request = stamp;
        }

        bool Act(OcrQueue.Word[] words)
        {
            if (Find("点击[领颌倾]取每周.{0,3}[道遒]具", new(600, 430, 450, 85)) is { } weekly)
                return Tap(weekly.Center);
            if (Find("每周.{0,2}获得[道遒]具[0-9]+个", new(600, 350, 500, 110)) is null)
                return false;
            weeklyChecked = true;
            if (dailyChecked)
                return completion.TrySetResult();
            return reader.RankPreviewNext() is { } next && Tap(next);

            OcrLabels.Hit? Find(string pattern, Rect area) =>
                OcrLabels.Find(words, pattern, area).FirstOrDefault(hit =>
                    OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 12)) is { Bounds.Width: > 0 } item ? item : null;
        }

        void TryScroll()
        {
            if (scrolls >= 2) return;
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!touch.Swipe(stamp, new(930, 330), new(930, 630), pressed: receipt)) return;
            input = (receipt.Task, true, false);
            nextAction = now + Qpc.Milliseconds(650);
        }

        bool Tap(ScreenPoint point, bool returnsPreview = false)
        {
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!screen.TapAt(point, touch, holdMs: 65, pressed: receipt))
                return false;
            input = (receipt.Task, false, returnsPreview);
            nextAction = now + Qpc.Milliseconds(650);
            return true;
        }
    }

    internal static bool IsExpandedPreview(GameScreenReader reader, Mat upright)
    {
        if (reader.RankPreviewNext() is null) return false;
        // The footer is invariant across ranks; sample the paper interior, not its rank-colored border.
        using var paper = new Mat(upright, new Rect(975, 346, 90, 62));
        Scalar tone = Cv2.Mean(paper); // upright RGBA
        return tone.Val0 >= 215 && tone.Val1 >= 175 && tone.Val2 >= 120 && tone.Val0 - tone.Val2 >= 24;
    }

    internal static ScreenPoint? ClaimableDailyButton(Mat rgba, int top, int bottom)
    {
        // Two strips inside the action column avoid text and left-side highlights.
        // A full-height green run is required wholly between the two verified headings.
        int start = 0, consecutive = 0;
        int endY = Math.Min(bottom, rgba.Height - 1);
        for (int y = Math.Max(0, top); y <= endY; y++)
        {
            if (y < bottom && IsClaimGreen(rgba.At<Vec4b>(y, 1081)) && IsClaimGreen(rgba.At<Vec4b>(y, 1208)))
            {
                if (consecutive++ == 0) start = y;
                continue;
            }
            if (consecutive is >= 45 and <= 88 && start > top && y < bottom)
                return new(1145, y - 20);
            consecutive = 0;
        }
        return null;
    }

    private static bool IsClaimGreen(Vec4b pixel) => pixel.Item1 > 140 && pixel.Item0 > 80 &&
        pixel.Item2 < 100 && pixel.Item1 - pixel.Item0 >= 17 && pixel.Item1 - pixel.Item2 >= 65;

    internal sealed class PreviewRecovery
    {
        private long? firstMiss;
        private int misses;
        private bool returned;

        internal bool CanReturn(long now)
        {
            firstMiss ??= now;
            return !returned && ++misses >= 3 && now - firstMiss.Value >= Qpc.Milliseconds(2500);
        }

        internal void MarkReturned() => returned = true;
        internal void Reset()
        {
            firstMiss = null;
            misses = 0;
            returned = false;
        }
    }

    internal sealed class RankTaskVision(string assets) : IDisposable
    {
        private readonly Mat daily = Load(assets, "rank-daily-heading");
        private readonly Mat story = Load(assets, "rank-story-heading");
        private readonly Mat currentTier = Load(assets, "rank-current-tier");
        private readonly Mat gray = new(), scores = new();
        internal readonly record struct Panel(ScreenPoint? Claim, bool AllRowsSettled, ScreenPoint? CurrentTier);

        internal bool AssetsReady => !daily.Empty() && !story.Empty() && !currentTier.Empty();

        internal Panel? Read(Mat rgba)
        {
            if (!AssetsReady) return null;
            using var strip = new Mat(rgba, new Rect(620, 216, 101, 451));
            Cv2.CvtColor(strip, gray, ColorConversionCodes.RGBA2GRAY);
            if (Match(daily) is not { } a || Match(story) is not { } b) return null;
            int top = 216 + a.Y + daily.Height;
            int bottom = 216 + b.Y;
            if (bottom - top is < 18 or > 386) return null;
            var claim = ClaimableDailyButton(rgba, top, bottom);
            if (claim is not null || !OnlySettledRows(rgba, top, bottom)) return new(claim, false, null);
            using var footer = new Mat(rgba, new Rect(22, 655, 205, 58));
            Cv2.CvtColor(footer, gray, ColorConversionCodes.RGBA2GRAY);
            ScreenPoint? tier = Match(currentTier) is { } button
                ? new(22 + button.X + currentTier.Width / 2, 655 + button.Y + currentTier.Height / 2) : null;
            return new(null, true, tier);
        }

        private static Mat Load(string assets, string name) => Cv2.ImRead(
            Path.Combine(assets, "daily-cleanup", name + ".png"), ImreadModes.Grayscale);

        private Point? Match(Mat template)
        {
            Cv2.MatchTemplate(gray, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double quality, out _, out Point at);
            return quality >= .91 ? at : null;
        }

        internal static bool OnlySettledRows(Mat rgba, int top, int bottom)
        {
            // Two close, verified headings prove an empty list. Otherwise require
            // complete blue rows; a partially loaded blank region is not checked.
            int last = top, run = 0, rows = 0;
            if (bottom - top < 38) return true;
            for (int y = top; y <= bottom; y++)
            {
                if (y < bottom && IsBlue(rgba.At<Vec4b>(y, 1081)) && IsBlue(rgba.At<Vec4b>(y, 1208)))
                {
                    run++;
                    continue;
                }
                if (run == 0) continue;
                if (run is < 45 or > 88 || y - run - last > 28 || ++rows > 4) return false;
                last = y;
                run = 0;
            }
            return rows > 0 && bottom - last <= 30;

            static bool IsBlue(Vec4b p) => p.Item0 is >= 65 and <= 145 && p.Item1 is >= 140 and <= 220 &&
                p.Item2 >= 210 && p.Item2 - p.Item0 >= 75;
        }

        public void Dispose()
        {
            daily.Dispose();
            story.Dispose();
            currentTier.Dispose();
            gray.Dispose();
            scores.Dispose();
        }
    }

    public void Dispose()
    {
        dailyVision?.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
