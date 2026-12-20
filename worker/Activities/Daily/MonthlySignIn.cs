using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class MonthlySignIn(string assets, OcrQueue ocr) : IActivity<SignInDecision>
{
    public static IActivity<SignInDecision> Create(string assets, OcrQueue ocr) =>
        new MonthlySignIn(assets, ocr);

    private readonly GameScreenReader reader = new(assets, monthly: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat ocrFrame = new();
    private readonly Mat ocrInput = new();
    private readonly Mat difference = new();
    private readonly TaskCompletionSource<SignInDecision> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene previous;
    private FrameStamp? request;
    private long activityStart;
    private long phaseGeneration;
    private long nextAction;
    private int scans;
    private (int ExpectedCount, Task<bool> Pressed)? claim;

    public Task<SignInDecision> Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        screen = reader.ReadMuMu(stamp, pixels, rgba);
        if (screen.Is(GameScene.MonthlySignIn))
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        else if (screen.Is(GameScene.Unknown) && RewardTooltipVisible(reader, rgba))
            screen = screen with { Back = new(462, 110) };
    }

    // A short drag over a reward can open its description. The dimmed calendar
    // alone is not sufficient: require both horizontal edges of the item panel.
    private static bool RewardTooltipVisible(GameScreenReader reader, Mat rgba) =>
        WeekendVision.Share(rgba, new(730, 446, 520, 1), static p => WeekendVision.Minimum(p) > 116) >= .95 &&
        WeekendVision.Share(rgba, new(730, 608, 520, 1), static p => WeekendVision.Minimum(p) > 116) >= .95 &&
        reader.Match("daily-cleanup/monthly-sidebar", dimmed: true) is not null;

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted)
            return;
        long now = Qpc.Now;
        if (phaseGeneration != stamp.Generation)
        {
            phaseGeneration = stamp.Generation;
            activityStart = now;
            request = null;
        }
        if (previous != screen.Scene)
        {
            previous = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - activityStart > Qpc.Milliseconds(30_000))
        {
            completion.TrySetException(new InvalidOperationException("未确认今日月签到状态。"));
            return;
        }
        if (now < nextAction)
            return;
        if (screen.Is(GameScene.Home) && screen.Tap(GameControl.OpenMonthlySignIn, touch, holdMs: 70))
        {
            nextAction = now + Qpc.Milliseconds(650);
            return;
        }
        if (screen.Is(GameScene.Reward) && screen.Tap(GameControl.ConfirmResult, touch, holdMs: 70))
        {
            nextAction = now + Qpc.Milliseconds(650);
            return;
        }
        if (!screen.Is(GameScene.MonthlySignIn) &&
            (screen.Tap(GameControl.Back, touch, holdMs: 70) ||
             screen.Is(GameScene.Guide) && screen.Tap(GameControl.Entry, touch, holdMs: 70)))
        {
            nextAction = now + Qpc.Milliseconds(650);
            return;
        }
        if (!screen.Is(GameScene.MonthlySignIn))
            return;

        var result = ocr.TakeConfirmed(stamp, item => request == item.Frame && ConfirmText(item.Words));
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 950))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is { } observed)
        {
            SignInDecision decision = Evaluate(bgra, observed.Words, screen.SignInSidebar, reader);
            if (claim is { } submitted && submitted.Pressed.IsCompletedSuccessfully && submitted.Pressed.Result &&
                decision.Count == submitted.ExpectedCount)
            {
                completion.TrySetResult(new(SignInAction.Complete, submitted.ExpectedCount));
                return;
            }
            switch (decision.Action)
            {
                case SignInAction.Complete:
                    completion.TrySetResult(decision);
                    return;
                case SignInAction.Claim when decision.Reward is { } reward && decision.Count is { } count:
                    var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (screen.TapAt(reward, touch, holdMs: 70, pressed: receipt))
                    {
                        claim = (count + 1, receipt.Task);
                        nextAction = now + Qpc.Milliseconds(800);
                        return;
                    }
                    break;
                case SignInAction.ScrollBack:
                case SignInAction.ScrollForward:
                    if (scans >= 5)
                    {
                        completion.TrySetException(new InvalidOperationException("滚动检查后仍无法确认今日月签到状态。"));
                        return;
                    }
                    bool down = decision.Action == SignInAction.ScrollBack;
                    // Keep both ends in the gutter, even if the SDK drops later moves.
                    int x = screen.SignInSidebar ? 862 : 950;
                    if (touch.Swipe(stamp, new(x, down ? 365 : 625), new(x, down ? 625 : 365)))
                    {
                        scans++;
                        nextAction = now + Qpc.Milliseconds(700);
                        return;
                    }
                    break;
            }
        }
        if (request is null)
        {
            bgra.CopyTo(ocrFrame);
            PrepareOcr(bgra, screen.SignInSidebar, ocrInput);
            ocr.Submit(stamp, "monthly-sign-in", ocrInput);
            request = stamp;
        }
    }

    private bool ConfirmText(OcrQueue.Word[] words)
    {
        Rect header = CounterRegion(screen.SignInSidebar);
        if (!OcrLabels.SameGlyphs(ocrFrame, bgra, new(header.X + 155, header.Y, 40, header.Height), 3))
            return false;
        if (words.Length == 0)
            return true;
        foreach (var word in words)
        {
            ScreenPoint center = word.Center;
            if (center.X < 130 || center.Y < 190 || center.Y >= 695)
                continue;
            int x = Math.Clamp(word.X, 0, FrameLoop.Width - 1);
            int y = Math.Clamp(word.Y, 0, FrameLoop.Height - 1);
            int width = Math.Clamp(word.Width, 1, FrameLoop.Width - x);
            int height = Math.Clamp(word.Height, 1, FrameLoop.Height - y);
            Rect rect = new(x, y, width, height);
            using var before = new Mat(ocrFrame, rect);
            using var after = new Mat(bgra, rect);
            Cv2.Absdiff(before, after, difference);
            var mean = Cv2.Mean(difference);
            if ((mean.Val0 + mean.Val1 + mean.Val2) / 3 > 12)
                return false;
        }
        return true;
    }

    private static Rect CounterRegion(bool sidebar) => sidebar ? new(640, 238, 230, 32) : new(515, 230, 230, 32);

    internal static void PrepareOcr(Mat bgra, bool sidebar, Mat destination)
    {
        bgra.CopyTo(destination);
        using var banner = destination.RowRange(0, 270);
        banner.SetTo(Scalar.Black);
        using var counter = new Mat(bgra, CounterRegion(sidebar));
        using var bright = counter.Clone();
        using var gold = new Mat();
        Cv2.InRange(counter, new Scalar(0, 70, 150, 0), new Scalar(135, 250, 255, 255), gold);
        bright.SetTo(Scalar.All(255), gold);
        // Preserve the card coordinates for input, and give the thin gold digits their own OCR line.
        using var line = new Mat(destination, new Rect(200, 40, 690, 96));
        Cv2.Resize(bright, line, line.Size(), interpolation: InterpolationFlags.Cubic);
    }

    internal static SignInDecision Evaluate(Mat bgra, OcrQueue.Word[] words, bool sidebar, GameScreenReader reader)
    {
        Match countMatch = CountText().Match(Compact(string.Concat(words.Select(word => word.Text))));
        int? count = countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out int value) ? value : null;
        if (count == 25)
            return new(SignInAction.Complete, count);
        if (count is null or > 25)
            return new(SignInAction.Wait);

        int first = sidebar ? 360 : 228;
        int spacing = sidebar ? 200 : 204;
        var cells = ReadCards(words, first, spacing, 25, out var visible);
        bool clippedSignedCard = false;
        foreach (int day in new[] { count.Value + 1, count.Value })
        {
            if (day < 1) continue;
            if (!cells.TryGetValue(day, out var point))
            {
                // While scrolling, the previous row's header can be clipped with its badge and border still visible.
                if (!cells.TryGetValue(day + 5, out var below)) continue;
                point = new(below.X, below.Y - (sidebar ? 258 : 263));
            }
            if (!Highlighted(bgra, point, 175))
                continue;
            if (day == count && point.Y < 270)
                clippedSignedCard = true;
            int top = Math.Max(280, point.Y + 155), bottom = Math.Min(700, point.Y + 207);
            bool checkedDay = bottom - top >= 34 && reader.Match("daily-cleanup/check",
                new Rect(point.X + 50, top, 57, bottom - top)) is not null;
            bool badgeBelowViewport = point.Y + 175 >= 700 && point.Y < 688;
            if (day == count && (checkedDay || badgeBelowViewport && DimmedHeader(bgra, point)))
                return new(SignInAction.Complete, count);
            if (day == count + 1 && !checkedDay && point.Y + 90 is >= 290 and <= 680)
                return new(SignInAction.Claim, count, new(point.X, point.Y + 90));
        }
        // OCR can miss every visible date while the list is settling. The signed day's badge
        // supplies the vertical anchor in its known column; earlier signed days lack the light border.
        if (count > 0)
        {
            int columnX = first + (count.Value - 1) % 5 * spacing;
            foreach (Rect band in new[] { new Rect(columnX + 50, 280, 57, 247), new Rect(columnX + 50, 482, 57, 218) })
                if (reader.Match("daily-cleanup/check", band) is { } badge &&
                    Highlighted(bgra, new(columnX, badge.Y - 181), 175))
                    return new(SignInAction.Complete, count);
        }
        // A clipped signed card can still have its border above the next row.
        // Continue exposing its badge instead of reversing because later dates were read.
        return new(!clippedSignedCard && visible.Count != 0 && visible.Min() > count
            ? SignInAction.ScrollBack : SignInAction.ScrollForward, count);
    }

    private static bool DimmedHeader(Mat bgra, ScreenPoint label)
    {
        // A claimed card keeps today's white outline while the game darkens the entire header.
        foreach (int x in new[] { label.X - 55, label.X + 55 })
        {
            Vec4b pixel = bgra.At<Vec4b>(label.Y, x);
            if (Math.Max(pixel.Item0, Math.Max(pixel.Item1, pixel.Item2)) >= 145) return false;
        }
        return true;
    }

    internal static Dictionary<int, ScreenPoint> ReadCards(OcrQueue.Word[] words, int first, int spacing,
        int days, out List<int> visible)
    {
        Dictionary<int, ScreenPoint> cells = [];
        visible = [];
        var cardWords = words.Where(word => word.Center is { X: >= 130 and < 1250, Y: >= 270 and < 700 }).ToArray();
        var text = new System.Text.StringBuilder();
        List<OcrQueue.Word> positions = [];
        foreach (var word in cardWords)
        {
            string compact = Compact(word.Text);
            text.Append(compact);
            for (int i = 0; i < compact.Length; i++)
                positions.Add(word);
        }
        foreach (Match match in DayText().Matches(text.ToString()))
        {
            if (!int.TryParse(match.Groups[1].Value, out int day))
                continue;
            var firstWord = positions[match.Index];
            var lastWord = positions[match.Index + match.Length - 1];
            if (Math.Abs(firstWord.Y - lastWord.Y) > 20 || lastWord.X - firstWord.X > 100)
                continue;
            int x = (firstWord.X + lastWord.X + lastWord.Width) / 2;
            int y = (firstWord.Center.Y + lastWord.Center.Y) / 2;
            int column = (int)Math.Round((x - first) / (double)spacing);
            if (column is < 0 or >= 5 || day < 1 || day > days || (day - 1) % 5 != column ||
                Math.Abs(x - (first + column * spacing)) > 25)
                continue;
            visible.Add(day);
            for (int target = 0; target < 5; target++)
            {
                int inferred = day + target - column;
                if (inferred >= 1 && inferred <= days)
                    cells[inferred] = new(first + target * spacing, y);
            }
        }
        return cells;
    }

    internal static bool Highlighted(Mat bgra, ScreenPoint point, int height)
    {
        int top = Math.Max(281, point.Y - 15);
        int bottom = Math.Min(695, point.Y + height);
        if (bottom - top < 35)
            return false;
        return CheckEdge(point.X - 88) && CheckEdge(point.X + 88);

        bool CheckEdge(int edge)
        {
            for (int x = Math.Max(0, edge - 4); x < Math.Min(FrameLoop.Width, edge + 5); x++)
            {
                int white = 0;
                for (int y = top; y < bottom; y++)
                {
                    Vec4b pixel = bgra.At<Vec4b>(y, x);
                    int min = Math.Min(pixel.Item0, Math.Min(pixel.Item1, pixel.Item2));
                    int max = Math.Max(pixel.Item0, Math.Max(pixel.Item1, pixel.Item2));
                    if (min > 205 && max - min < 55)
                        white++;
                }
                if (white > .35 * (bottom - top))
                    return true;
            }
            return false;
        }
    }

    private static string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c))).Replace('夭', '天');

    [GeneratedRegex("本月累计签到([0-9]+)次")]
    private static partial Regex CountText();

    [GeneratedRegex("(?:第)?([0-9]+)天")]
    private static partial Regex DayText();

    public void Dispose()
    {
        difference.Dispose();
        ocrInput.Dispose();
        ocrFrame.Dispose();
        rgba.Dispose();
        bgra.Dispose();
        reader.Dispose();
    }
}
