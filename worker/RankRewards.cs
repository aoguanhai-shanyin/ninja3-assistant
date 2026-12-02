using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RankRewards(string assets, OcrQueue ocr) : IActivity
{
    public static IActivity Create(string assets, OcrQueue ocr) =>
        new RankRewards(assets, ocr);

    private static readonly Rect Sections = new(600, 210, 640, 470);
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
    private FrameStamp? request;
    private int scrolls;
    private bool dailyChecked;
    private bool weeklyChecked;

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) =>
        screen = reader.ReadMuMu(stamp, pixels, rgba);

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted)
            return;
        long now = Qpc.Now;
        if (stamp.Generation != generation)
        {
            generation = stamp.Generation;
            request = null;
            sceneSince = now;
        }
        if (screen.Scene != priorScene)
        {
            priorScene = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - sceneSince > Qpc.Milliseconds(35_000))
        {
            completion.TrySetException(new InvalidOperationException("未确认忍阶任务区域或每周奖励状态。"));
            return;
        }
        if (now < nextAction)
            return;
        if (screen.Find(GameControl.OpenNinjaRank) is { } rank && Tap(rank) ||
            screen.Is(GameScene.Reward) && screen.ConfirmResult is { } confirm && Tap(confirm) ||
            screen.Scene is not (GameScene.RankTasks or GameScene.RankPreview or GameScene.Home or GameScene.Reward) &&
            screen.Back is { } back && Tap(back))
            return;
        if (screen.Scene is not (GameScene.RankTasks or GameScene.RankPreview))
            return;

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
            ocr.Submit(stamp, "rank-rewards", bgra, new Rect(590, 0, 690, 720));
            request = stamp;
        }

        bool Act(OcrQueue.Word[] words)
        {
            var daily = Find("每日任务", Sections);
            var main = Find("主线任务", Sections);
            if (daily is { } heading && main is { } mainline && heading.Bounds.Bottom < mainline.Bounds.Y)
            {
                int top = heading.Bounds.Bottom;
                int bottom = mainline.Bounds.Y;
                Rect buttons = new(1060, top, 175, bottom - top);
                if (Find("点击[领颌倾]取", buttons) is { } claim)
                    return Tap(claim.Center);
                if (GreenButtons(rgba, buttons) < .1 &&
                    (Find("已领取|点击前往", buttons) is not null || bottom - top < 40 ||
                     Find("每日任务(?:已)?全部完成", new(600, top, 635, bottom - top)) is not null))
                {
                    dailyChecked = true;
                    return weeklyChecked ? completion.TrySetResult() : Tap(new(135, 685));
                }
                return false;
            }
            if (Find("特殊[忍思]阶", new(1080, 0, 170, 120)) is not null)
            {
                if (Find("点击[领颌倾]取每周.{0,3}[道遒]具", new(600, 430, 450, 85)) is { } weekly)
                    return Tap(weekly.Center);
                if (Find("每周.{0,2}获得[道遒]具[0-9]+个", new(600, 350, 500, 110)) is not null)
                    weeklyChecked = true;
                if (!weeklyChecked)
                    return false;
                if (dailyChecked)
                    return completion.TrySetResult();
                return Find("下一[忍思]?阶", new(1030, 660, 220, 60)) is { } next && Tap(next.Center);
            }
            if (screen.Is(GameScene.RankPreview))
                return screen.Back is { } previous && Tap(previous);
            if (scrolls < 2 && touch.Swipe(stamp, new(930, 330), new(930, 630)))
            {
                scrolls++;
                nextAction = now + Qpc.Milliseconds(650);
                return true;
            }
            return false;

            OcrLabels.Hit? Find(string pattern, Rect area) =>
                OcrLabels.Find(words, pattern, area).FirstOrDefault(hit =>
                    OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 12)) is { Bounds.Width: > 0 } item ? item : null;
        }

        bool Tap(ScreenPoint point)
        {
            if (!screen.TapAt(point, touch, holdMs: 70))
                return false;
            nextAction = now + Qpc.Milliseconds(650);
            return true;
        }
    }

    private static unsafe double GreenButtons(Mat rgba, Rect area)
    {
        int green = 0;
        for (int y = area.Y; y < area.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)rgba.Ptr(y);
            for (int x = area.X; x < area.Right; x++)
                if (row[x].Item1 > 140 && row[x].Item0 > 80 && row[x].Item2 < 100)
                    green++;
        }
        return green / (double)(area.Width * area.Height);
    }

    public void Dispose()
    {
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
