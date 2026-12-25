using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class VillageSweep(string assets, OcrQueue ocr, Func<DateTimeOffset?> houseDeadline,
    Func<DateTimeOffset>? clock = null) : IVillageActivity, IDeferredActivityHandoff
{
    public static IVillageActivity Create(string assets, OcrQueue ocr, Func<DateTimeOffset?> houseDeadline) =>
        new VillageSweep(assets, ocr, houseDeadline);

    private const int SweepCost = 5, MinutesPerRice = 30;
    private static readonly Rect Header = new(0, 190, 1280, 70);
    private static readonly Rect HallCardTitles = new(0, 118, FrameLoop.Width, 126);
    private static readonly Rect Food = new(1160, 15, 65, 60);
    private static readonly Rect Counter = new(1174, 36, 47, 25);
    private static readonly Rect SelectedStageAttempts = new(1010, 570, 260, 55);
    internal static readonly ScreenPoint DismissRewardTooltip = new(1000, 90);
    private readonly GameScreenReader reader = new(assets, village: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat counterImage = new();
    private readonly Mat cachedCounter = new();
    private readonly Mat scaledCounter = new();
    private readonly Mat paddedCounter = new();
    private readonly Mat repeatedCounter = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StageScan stages = new();
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene previous;
    private FrameStamp? request;
    private bool readingCounter;
    private bool counterNeeded;
    private int counterVariant;
    private int? cachedFood;
    private int? selected;
    private int? awaitingSweep;
    private int foodBeforeSweep;
    private long generation;
    private long nextAction;
    private long sceneStart;

    private readonly ActivityHandoff handoff = new();
    public bool IsExtra => false;
    public bool Parked => handoff.Parked;
    public void RequestHandoff(bool requested) => handoff.Requested = requested;
    public void Resume()
    {
        handoff.Reset();
        selected = cachedFood = null;
        counterNeeded = false;
        stages.ResumeScan();
    }

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;
    public DateTimeOffset? RecheckAt { get; private set; }
    public string CompletionStatus { get; private set; } = "";
    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        screen = reader.ReadMuMu(stamp, pixels, rgba);
        if (RewardTooltipVisible(reader, rgba))
            screen = new(stamp, GameScene.VillageRewardTooltip, Back: DismissRewardTooltip);
    }

    internal static bool RewardTooltipVisible(GameScreenReader reader, Mat rgba) =>
        WeekendVision.Share(rgba, new(142, 314, 520, 1), static p => WeekendVision.Minimum(p) > 116) >= .95 &&
        WeekendVision.Share(rgba, new(142, 490, 520, 1), static p => WeekendVision.Minimum(p) > 116) >= .95 &&
        reader.Match("daily-cleanup/trial", dimmed: true) is not null;

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted || Parked)
            return;
        long now = Qpc.Now;
        if (stamp.Generation != generation)
        {
            generation = stamp.Generation;
            request = null;
            sceneStart = now;
        }
        if (screen.Scene != previous)
        {
            previous = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - sceneStart > Qpc.Milliseconds(40_000))
        {
            Fail("未确认饭团数量、关卡次数或扫荡结果。");
            return;
        }
        if (now < nextAction)
            return;
        if (handoff.Requested && awaitingSweep is null &&
            screen.Scene is GameScene.Home or GameScene.Hall or GameScene.VillageTrial)
            handoff.TryBegin();
        if (handoff.Returning)
        {
            if (screen.Is(GameScene.Home)) handoff.ConfirmHome();
            else if (screen.Scene is GameScene.Hall or GameScene.VillageTrial && screen.Back is { } exit) Tap(exit);
            return;
        }
        if (screen.Entry is not null && screen.Find(GameControl.OpenGatheringHall) is { } entrance && Tap(entrance) ||
            screen.Is(GameScene.Reward) && screen.ConfirmResult is { } confirm && Tap(confirm) ||
            screen.Is(GameScene.Guide) && screen.Entry is { } guide && Tap(guide) ||
            screen.Scene is not (GameScene.Home or GameScene.Hall or GameScene.VillageTrial or GameScene.Reward) &&
            screen.Back is { } back && Tap(back))
            return;
        if (screen.Scene is not (GameScene.Hall or GameScene.VillageTrial))
            return;

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(stamp, item => request == item.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 900))
            request = null;
        if (result?.Error is { } failure)
        {
            completion.TrySetException(failure);
            return;
        }
        if (result is { } verified)
        {
            if (readingCounter)
            {
                if (SameCounter(evidence, bgra) && ParseCounter(verified.Text) is { } recognized)
                {
                    cachedFood = recognized;
                    using var patch = new Mat(bgra, Counter);
                    patch.CopyTo(cachedCounter);
                }
                counterVariant = (counterVariant + 1) % 3;
                counterNeeded = false;
            }
            else if (Act(verified.Words))
                return;
        }
        if (request is null)
        {
            readingCounter = counterNeeded && screen.Is(GameScene.VillageTrial) && PrepareCounter();
            if (screen.Is(GameScene.Hall))
            {
                using var titles = new Mat(bgra, HallCardTitles);
                titles.CopyTo(evidence);
                ocr.Submit(stamp, "village-hall-card-titles", evidence);
            }
            else
            {
                bgra.CopyTo(evidence);
                ocr.Submit(stamp, "village-trial", readingCounter ? repeatedCounter : bgra);
            }
            request = stamp;
        }

        bool Act(OcrQueue.Word[] words)
        {
            if (screen.Is(GameScene.Hall))
            {
                using var titles = new Mat(bgra, HallCardTitles);
                var label = OcrLabels.Find(words, "忍[村材].?[试拭][炼烁]",
                    new(0, 0, titles.Width, titles.Height)).FirstOrDefault();
                if (label.Bounds.Width == 0)
                    return Swipe(new(1120, 400), new(320, 400));
                return OcrLabels.SameGlyphs(evidence, titles, label.Bounds, 12) && Tap(new(label.Center.X, 400));
            }
            if (!SameCounter(evidence, bgra))
                return false;
            int? food = Fresh(words, "[0-9]+", Food).FirstOrDefault() is { Bounds.Width: > 0 } number &&
                int.TryParse(number.Text, out int amount) ? amount : reader.TrialFoodTemplate();
            if (food is null && ShowsSingleRice(bgra))
                food = 1;
            if (food is null && ShowsFiveRice(bgra))
                food = 5;
            if (food is null && cachedFood is { } cached)
            {
                using var current = new Mat(bgra, Counter);
                if (SameGlyphMask(cachedCounter, current))
                    food = cached;
                else
                    cachedFood = null;
            }
            if (food is null)
            {
                counterNeeded = true;
                return false;
            }
            var wall = clock?.Invoke() ?? DateTimeOffset.UtcNow;
            var ready = EarliestSweep(food.Value, houseDeadline(), wall);
            if (ready != wall)
            {
                RecheckAt = ready;
                CompletionStatus = $"可用于扫荡的饭团不足，预计 {ready.ToLocalTime():HH:mm} 复查忍村试炼。";
                return completion.TrySetResult();
            }
            if (awaitingSweep is not null && foodBeforeSweep - food >= SweepCost)
                awaitingSweep = null;
            if (handoff.Requested && awaitingSweep is null) return true;
            bool exhausted = Fresh(words, "今日[挑祧]战次数已用完", new(1000, 620, 260, 60)).Any();
            int lowest = int.MaxValue, highest = 0, rightmostX = 0;
            foreach (var heading in Fresh(words, "第[0-9]+关", Header).OrderByDescending(value => value.Center.X))
            {
                if (!int.TryParse(heading.Text[1..^1], out int stage) || stage <= 0)
                    continue;
                int x = heading.Center.X;
                lowest = Math.Min(lowest, stage);
                if (stage > highest)
                {
                    highest = stage;
                    rightmostX = x;
                }
                if (stages.Unavailable.Contains(stage))
                    continue;
                int left = Math.Max(0, x - 105);
                Rect panel = new(left, 270, Math.Min(FrameLoop.Width, x + 110) - left, 300);
                string content = AreaText(words, panel);
                if (content.Contains("首次通关", StringComparison.Ordinal))
                {
                    stages.Unavailable.Add(stage);
                    sceneStart = now;
                    continue;
                }
                bool highlighted = Selected(rgba, x);
                // The game can retain a highlighted stage when a new task starts.
                int? count = Attempts(content) ?? (highlighted && OcrLabels.SameGlyphs(evidence, bgra, SelectedStageAttempts, 12)
                    ? Attempts(AreaText(words, SelectedStageAttempts)) : null);
                if (count == 0 || count is null && exhausted && highlighted)
                {
                    stages.Unavailable.Add(stage);
                    sceneStart = now;
                    continue;
                }
                if (count is null && (selected == stage || !content.Contains("关奖励", StringComparison.Ordinal)))
                    return false;
                if (selected != stage || !highlighted)
                {
                    if (Tap(new(x, 262)))
                        selected = stage;
                    return true;
                }
                if (awaitingSweep is not null || !Fresh(words, "扫荡", new(800, 620, 195, 57)).Any())
                    return false;
                if (Tap(new(895, 649)))
                {
                    awaitingSweep = stage;
                    foodBeforeSweep = food.Value;
                }
                return true;
            }
            if (highest == 0)
                return false;
            // A rank-gated final card has no stage number and shows the required rank in its reward area.
            bool lockedEndCard = rightmostX < FrameLoop.Width - 230 &&
                Fresh(words, "星解锁", new(1050, 375, 230, 85))
                    .Any(label => label.Center.X - rightmostX is >= 145 and <= 310);
            switch (stages.Next(lowest, highest, rightmostX, lockedEndCard, () => sceneStart = now))
            {
                case ScanAction.Complete:
                    CompletionStatus = "已检查全部关卡，本日可扫荡次数已用完。";
                    return completion.TrySetResult();
                case ScanAction.Incomplete:
                    return Fail("仍有未能确认的关卡或扫荡次数。");
                case ScanAction.Right:
                    if (!Swipe(new(820, 304), new(460, 304), 440))
                        return false;
                    stages.RememberRightSwipe(highest, rightmostX);
                    return true;
                default:
                    return Swipe(new(460, 304), new(820, 304), 440);
            }
        }

        bool Tap(ScreenPoint point)
        {
            if (!screen.TapAt(point, touch, holdMs: 70))
                return false;
            nextAction = now + Qpc.Milliseconds(650);
            return true;
        }
        bool Swipe(ScreenPoint start, ScreenPoint end, int durationMs = 210)
        {
            if (!touch.Swipe(stamp, start, end, durationMs))
                return false;
            nextAction = now + Qpc.Milliseconds(650);
            return true;
        }
    }

    internal enum ScanAction { Right, Left, Complete, Incomplete }

    internal sealed class StageScan
    {
        internal HashSet<int> Unavailable { get; } = [];
        private (int Stage, int X)? beforeRightSwipe;
        private int stableRightSwipes;
        private int? lastStage;
        private int lowestOnReturn;

        internal void ResumeScan()
        {
            beforeRightSwipe = null;
            stableRightSwipes = 0;
        }

        internal void RememberRightSwipe(int stage, int x) => beforeRightSwipe = (stage, x);

        internal ScanAction Next(int lowest, int highest, int rightmostX, bool lockedEndCard = false,
            Action? onReturnProgress = null)
        {
            if (lastStage is null)
            {
                // At the right edge the same heading stays in place after scrolling towards later stages.
                if (beforeRightSwipe is { } before)
                {
                    stableRightSwipes = before.Stage == highest && Math.Abs(before.X - rightmostX) <= 4
                        ? stableRightSwipes + 1 : 0;
                    beforeRightSwipe = null;
                }
                if (stableRightSwipes < 2)
                    return ScanAction.Right;
                // A missing final heading would leave room for another whole card at the right.
                if (rightmostX < FrameLoop.Width - 230 && !lockedEndCard)
                    return ScanAction.Incomplete;
                lastStage = highest;
                lowestOnReturn = lowest;
            }
            // Revisiting known cards can take longer than the timeout. Only a newly confirmed
            // lower heading extends the scan, never a swipe request or a bounce between pages.
            if (lowest < lowestOnReturn)
            {
                lowestOnReturn = lowest;
                onReturnProgress?.Invoke();
            }
            if (lowest > 1)
                return ScanAction.Left;
            return Unavailable.Count >= lastStage.Value && Enumerable.Range(1, lastStage.Value).All(Unavailable.Contains)
                ? ScanAction.Complete : ScanAction.Incomplete;
        }
    }

    private IEnumerable<OcrLabels.Hit> Fresh(OcrQueue.Word[] words, string pattern, Rect area) =>
        OcrLabels.Find(words, pattern, area).Where(hit => OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 12));

    private static string AreaText(OcrQueue.Word[] words, Rect area) =>
        OcrLabels.Compact(string.Concat(words.Where(word => area.Contains(new Point(word.Center.X, word.Center.Y)))
            .Select(word => word.Text))).Replace("铫战", "挑战").Replace("坎数", "次数");

    private static int? Attempts(string text)
    {
        Match match = AttemptCount().Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, out int attempts) ? attempts : null;
    }

    // Have the full fee one retry interval early. A retry is never a new training countdown.
    internal static int FoodReserve(DateTimeOffset? deadline, DateTimeOffset now)
    {
        if (deadline is not { } finish) return 5;
        var spare = finish - now - HouseTraining.RetryInterval;
        return 5 - Math.Clamp((int)(spare.TotalMinutes / MinutesPerRice), 0, 5);
    }

    internal static DateTimeOffset EarliestSweep(int food, DateTimeOffset? deadline, DateTimeOffset now)
    {
        // As training approaches, a recovered rice ball may itself need to be reserved.
        var candidate = now;
        while (food < SweepCost + FoodReserve(deadline, candidate))
        {
            candidate = candidate.AddMinutes(MinutesPerRice);
            food++;
        }
        // The 05:00 reset replenishes stage attempts, not rice.
        return candidate;
    }

    internal static bool SameCounter(Mat before, Mat after)
    {
        using var old = new Mat(before, Counter);
        using var current = new Mat(after, Counter);
        return SameGlyphMask(old, current);
    }

    private static unsafe bool SameGlyphMask(Mat before, Mat after)
    {
        for (int y = 0; y < Counter.Height; y++)
        {
            Vec4b* old = (Vec4b*)before.Ptr(y);
            Vec4b* current = (Vec4b*)after.Ptr(y);
            for (int x = 0; x < Counter.Width; x++)
                if (Glyph(old[x]) != Glyph(current[x]))
                    return false;
        }
        return true;
    }

    private static bool Glyph(Vec4b pixel)
    {
        int min = Math.Min(pixel.Item0, Math.Min(pixel.Item1, pixel.Item2));
        int max = Math.Max(pixel.Item0, Math.Max(pixel.Item1, pixel.Item2));
        return min >= 180 && max - min <= 35;
    }

    internal static unsafe bool ShowsSingleRice(Mat bgra)
    {
        // In the centered wallet label, the 1 has a four-pixel cap and a two-pixel stem.
        // Check the empty space around it as well, so a multi-digit balance cannot match.
        Rect digit = new(1195, 42, 4, 12);
        for (int y = Counter.Top; y < Counter.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)bgra.Ptr(y);
            for (int x = Counter.Left; x < Counter.Right; x++)
            {
                bool ink = digit.Contains(new Point(x, y)) && (y < digit.Top + 2 || x >= digit.Left + 2);
                if (Glyph(row[x]) != ink)
                    return false;
            }
        }
        return true;
    }

    internal static unsafe bool ShowsFiveRice(Mat bgra)
    {
        if (bgra.Type() != MatType.CV_8UC4 || bgra.Width < Counter.Right || bgra.Height < Counter.Bottom)
            return false;
        // A lone 5 has an upper-left stem, a lower-right arc and three horizontal
        // strokes. Require the complete shape and a clear margin on both sides.
        for (int y = Counter.Top; y < Counter.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)bgra.Ptr(y);
            for (int x = Counter.Left; x < Counter.Right; x++)
            {
                int dx = x - 1193;
                bool ink = (y - 42) switch
                {
                    0 => dx is >= 1 and <= 7,
                    1 or 5 => dx is >= 1 and <= 6,
                    2 or 3 => dx is 1 or 2,
                    4 => dx is >= 1 and <= 5,
                    6 => dx is >= 5 and <= 7,
                    7 or 8 => dx is 6 or 7,
                    9 => dx is 0 or >= 5 and <= 7,
                    10 or 11 => dx is >= 0 and <= 6,
                    12 => dx == 3,
                    _ => false
                };
                if (Glyph(row[x]) != ink)
                    return false;
            }
        }
        return true;
    }

    private unsafe bool PrepareCounter()
    {
        counterImage.Create(Counter.Height, Counter.Width, MatType.CV_8UC1);
        for (int y = 0; y < Counter.Height; y++)
        {
            Vec4b* source = (Vec4b*)bgra.Ptr(Counter.Y + y);
            byte* destination = (byte*)counterImage.Ptr(y);
            for (int x = 0; x < Counter.Width; x++)
                destination[x] = Glyph(source[Counter.X + x]) ? (byte)255 : (byte)0;
        }
        Rect contents = Cv2.BoundingRect(counterImage);
        if (contents.Width == 0 || contents.Height == 0)
            return false;
        (int factor, int border, bool invert) = counterVariant switch
        {
            1 => (5, 24, true),
            2 => (5, 32, false),
            _ => (3, 32, false)
        };
        using var glyphs = new Mat(counterImage, contents);
        Cv2.Resize(glyphs, scaledCounter, default, factor, factor, InterpolationFlags.Nearest);
        if (invert)
            Cv2.BitwiseNot(scaledCounter, scaledCounter);
        Cv2.CopyMakeBorder(scaledCounter, paddedCounter, border, border, border, border,
            BorderTypes.Constant, Scalar.All(invert ? 255 : 0));
        Cv2.HConcat([paddedCounter, paddedCounter, paddedCounter], repeatedCounter);
        Cv2.CvtColor(repeatedCounter, repeatedCounter, ColorConversionCodes.GRAY2BGRA);
        return true;
    }

    private static int? ParseCounter(string? text)
    {
        string normalized = (text ?? "").Replace('》', ' ').Trim();
        if (normalized == "0")
            return 0;
        Match match = RepeatedDigits().Match(normalized);
        return match.Success && int.TryParse(match.Groups[1].Value, out int result) ? result : null;
    }

    internal static unsafe bool Selected(Mat rgba, int x)
    {
        foreach (int edge in new[] { x - 113, x + 113 })
        {
            if (edge < 0 || edge >= FrameLoop.Width)
                return false;
            bool marked = false;
            for (int column = Math.Max(0, edge - 6); column < Math.Min(FrameLoop.Width, edge + 7); column++)
            {
                int colored = 0;
                for (int y = 312; y < 494; y++)
                {
                    Vec4b p = ((Vec4b*)rgba.Ptr(y))[column];
                    if (p.Item0 >= 220 && p.Item1 >= 90 && p.Item0 - p.Item1 >= 62 && p.Item2 < 100)
                        colored++;
                }
                if (colored >= .85 * (494 - 312))
                {
                    marked = true;
                    break;
                }
            }
            if (!marked)
                return false;
        }
        return true;
    }

    private bool Fail(string reason) => completion.TrySetException(new InvalidOperationException(reason));

    [GeneratedRegex(@"挑战次数?\D{0,3}([0-9]+)")]
    private static partial Regex AttemptCount();

    [GeneratedRegex(@"^([0-9]+)\s+\1\s+\1$")]
    private static partial Regex RepeatedDigits();

    public void Dispose()
    {
        repeatedCounter.Dispose();
        paddedCounter.Dispose();
        scaledCounter.Dispose();
        cachedCounter.Dispose();
        counterImage.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
