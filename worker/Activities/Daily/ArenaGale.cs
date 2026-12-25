using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class ArenaGale(string assets, OcrQueue ocr, DailyProgress progress, DateOnly day,
    Action<string> status, Func<int>? reservedRice = null) : IActivity<bool>
{
    public static IActivity<bool> Create(string assets, OcrQueue ocr, DailyProgress progress, DateOnly day,
        Action<string> status, Func<int> reservedRice) => new ArenaGale(assets, ocr, progress, day, status, reservedRice);

    private enum Page { Unknown, Home, Duel, Previous, Classic, Gale, Prepare, Relay, Ranking, Score }
    private readonly record struct View(Page Page, ScreenPoint Point = default);
    private static readonly ScreenPoint Portal = new(1068, 352), Scroll = new(1068, 453),
        Start = new(980, 629), Back = new(60, 48);
    private readonly GameScreenReader reader = new(assets, freeAttempts: true, arena: true);
    private readonly WorkshopCourse course = new();
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DailyProgress.ArenaGaleProgress? attempt = progress.ReadArenaGale(day);
    private bool Racing => attempt is { Settled: false };
    private bool Returning => noRice || attempt is { Settled: true };
    private bool noRice, relayed, inRun;
    private long nextTap, lastProgress = Qpc.Now, generation, sequence;
    private FrameStamp? request;
    private View view, previous, lastPress;
    private Task<bool>? receipt;

    public Task<bool> Completion => completion.Task;
    public bool CanReceiveBountyInvite => attempt is null && !noRice && view.Page == Page.Home && receipt is null;
    public CaptureContext CaptureMode => Racing ? CaptureContext.Combat : CaptureContext.Work;
    public int CaptureRate => Racing ? FrameLoop.FullRate : FrameLoop.MenuRate;

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        view = Read(frame);
    }

    private View Read(FrameStamp frame)
    {
        if (Racing)
        {
            if (ScoreVisible(rgba)) return new(Page.Score, new(1034, 658));
            if (RankingVisible(rgba)) return new(Page.Ranking, new(468, 653));
            if (!relayed && FreeRelay(rgba, course) is { } free) return new(Page.Relay, free);
            // The run plays itself. Never use menu taps for a paid relay or revival.
            if (inRun) return default;
        }
        if (attempt is { Settled: true } && ScoreVisible(rgba))
            return new(Page.Score, new(1034, 658));
        if (Lobby(rgba) is { } lobby) return lobby;
        if (PreparationVisible(rgba)) return new(Page.Prepare);
        var screen = reader.ReadUpright(frame, rgba);
        if (screen.Find(GameControl.OpenDuelArena) is { } entrance) return new(Page.Home, entrance);
        if (reader.Match("daily-cleanup/duel-arena-menu") is not null)
            return new(Page.Duel, Returning ? new(75, 55) : new(430, 400));
        if (ArenaRewards.TournamentBack(reader, rgba) is { } back) return new(Page.Previous, back);
        if (reader.ArenaSettlement(rgba) is { } settlement) return new(Page.Previous, settlement);
        if (screen.Is(GameScene.Reward) && screen.ConfirmResult is { } reward) return new(Page.Previous, reward);
        return default;
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || frame.Sequence <= sequence || !touch.IsCurrent(frame)) return;
        sequence = frame.Sequence;
        if (!CheckReceipt()) return;
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            // An outside handoff or reconnect may have returned to the home screen.
            inRun = false;
            lastPress = default;
            generation = frame.Generation;
            request = null;
            previous = default;
        }
        if (now - lastProgress > Qpc.Milliseconds(Racing ? 360_000 : 45_000))
        {
            completion.TrySetException(Racing
                ? new ActivityDeferredTodayException("疾风已尝试开局，未确认成绩，今天不重复开局")
                : new TimeoutException("未确认竞技场疾风页面或可用道具。"));
            return;
        }
        if (view != previous)
        {
            previous = view;
            request = null;
            if (touch.ChangeScene(frame)) generation = frame.Generation + 1;
            return;
        }
        if (now < nextTap) return;
        if (Racing)
        {
            if (view.Page == Page.Score)
            {
                progress.RecordArenaGale(day, settled: true);
                attempt = new(1, day, true);
                status("竞技场疾风成绩已确认，返回主页。");
            }
            else if (view.Page is Page.Home or Page.Duel or Page.Gale or Page.Classic or Page.Prepare)
            {
                completion.TrySetException(new ActivityDeferredTodayException("已有开局记录但未确认成绩，今天不重复开局"));
                return;
            }
            else if (view.Page is not (Page.Ranking or Page.Relay)) return;
        }

        switch (view.Page)
        {
            case Page.Home when Returning:
                completion.TrySetResult(!noRice);
                return;
            case Page.Classic or Page.Gale or Page.Prepare when Returning:
                Press(Back);
                return;
            case Page.Unknown or Page.Prepare:
                ReadLabels();
                return;
            default:
                Press(view.Point);
                return;
        }

        void ReadLabels()
        {
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            var result = ocr.TakeConfirmed(frame, item => item.Frame == request);
            if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 950)) request = null;
            if (result?.Error is { } error)
            {
                completion.TrySetException(error);
                return;
            }
            if (result is not null)
            {
                var point = view.Page == Page.Prepare ? Prepare(result.Words, evidence, bgra, rgba, reservedRice?.Invoke() ?? 0)
                    : ArenaRewards.PreviousResult(result.Words, evidence, bgra);
                if (point is { } action)
                {
                    if (action == Back) noRice = true;
                    Press(action);
                    return;
                }
            }
            if (request is not null) return;
            bgra.CopyTo(evidence);
            ocr.Submit(frame, "arena-gale", bgra, view.Page == Page.Prepare
                ? new Rect(700, 18, 554, 520) : new Rect(155, 30, 810, 680));
            request = frame;
        }

        void Press(ScreenPoint point)
        {
            var action = new View(view.Page, point);
            if (lastPress == action) return;
            var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!new GameScreen(frame, GameScene.Unknown).TapAt(point, touch, holdMs: 70, pressed: pressed)) return;
            lastPress = action;
            receipt = pressed.Task;
            nextTap = now + Qpc.Milliseconds(600);
        }
    }

    private bool CheckReceipt()
    {
        if (receipt is null) return true;
        if (!receipt.IsCompleted) return false;
        var pressed = receipt;
        receipt = null;
        if (!pressed.IsCompletedSuccessfully || !pressed.Result)
        {
            lastPress = default;
            return true;
        }
        lastProgress = Qpc.Now;
        if (lastPress.Page == Page.Prepare && lastPress.Point == Start)
        {
            // Reserve today's sole attempt on SDK down. Only the final score settles it.
            progress.RecordArenaGale(day, settled: false);
            attempt = new(1, day, false);
            inRun = true;
            status("竞技场疾风已按下开始，等待免费接力和结算。");
            return false;
        }
        if (lastPress.Page == Page.Relay)
        {
            relayed = true;
            status("竞技场疾风已选择 0 勾玉接力。");
        }
        return true;
    }

    internal static ScreenPoint? Prepare(OcrQueue.Word[] words, Mat evidence, Mat current, Mat rgba, int reservedRice = 0)
    {
        OcrLabels.Hit? Find(string pattern, Rect area) => OcrLabels.FindStable(words, evidence, current, pattern, area);
        if (!PreparationVisible(rgba) ||
            Find("疾风模式", new(810, 275, 269, 44)) is null ||
            Find("传送符", new(812, 331, 105, 45)) is null ||
            Find("替身卷轴", new(816, 430, 216, 47)) is null ||
            RiceCount(words, evidence, current, rgba) is not { } count) return null;
        if (count <= reservedRice) return Back;

        // Both yellow buttons to the right buy items. Only touch a verified checkbox.
        if (Find("^本周免费次数:?[0-9]{1,2}$", new(917, 330, 132, 48)) is not { } label)
            return null;
        int remaining = int.Parse(label.Text.AsSpan("本周免费次数".Length).TrimStart(':'));
        if (Checked(rgba, Portal) is not { } portal || Checked(rgba, Scroll) is not { } scroll)
            return null;
        if (portal != (remaining > 0)) return Portal;
        if (scroll) return Scroll;
        return Start;
    }

    private static int? RiceCount(OcrQueue.Word[] words, Mat evidence, Mat current, Mat rgba)
    {
        // A fourth currency moves the whole rice counter left. The old position
        // then contains the coin balance, so locate the onigiri and plus first.
        int x = RiceIcon(760) ? 760 : RiceIcon(900) ? 900 : 0;
        if (x == 0) return null;
        var digits = new Rect(x - 27, 42, 52, 26);
        if (!OcrLabels.SameGlyphs(evidence, current, digits)) return null;
        if (OcrLabels.FindStable(words, evidence, current, "^[0-9]{1,3}$", digits) is { } rice)
            return int.Parse(rice.Text);

        // OCR sometimes combines a single narrow 1 with the adjacent + and
        // returns only "+". Require the centered upright stroke and its cap.
        using var patch = new Mat(rgba, digits);
        using var ink = new Mat();
        Cv2.InRange(patch, new Scalar(191, 191, 191, 0), Scalar.All(255), ink);
        var box = Cv2.BoundingRect(ink);
        // A single 4 can be omitted entirely. Check the crossbar and right stem,
        // with empty pixels below the left edge to distinguish it from a zero.
        if (box is { X: 22, Y: 6, Width: 9, Height: 13 } && Cv2.CountNonZero(ink) is >= 50 and <= 62 &&
            Share(rgba, new(x - 5, 56, 9, 2), White) >= .8 &&
            Share(rgba, new(x + 1, 49, 2, 12), White) >= .8 &&
            Share(rgba, new(x - 5, 58, 4, 3), White) == 0)
            return 4;
        return box is { X: 22 or 23, Y: 5 or 6, Width: 4 or 5, Height: 13 or 14 } &&
            Cv2.CountNonZero(ink) is >= 26 and <= 38 &&
            Share(rgba, new(x - 4, 48, 4, 3), White) >= .5 &&
            Share(rgba, new(x - 1, 51, 3, 10), White) >= .5 ? 1 : null;

        bool RiceIcon(int center) =>
            Share(rgba, new(center - 72, 37, 37, 35), Green) > .06 &&
            Share(rgba, new(center - 66, 38, 26, 17), White) > .12 &&
            Share(rgba, new(center + 33, 41, 24, 25), White) is > .12 and < .30;
    }

    private static bool? Checked(Mat image, ScreenPoint center)
    {
        var area = new Rect(center.X - 13, center.Y - 14, 27, 27);
        if (Share(image, area, static p => p.Item0 is >= 33 and < 56 && p.Item1 is >= 60 and < 88 &&
            p.Item2 is >= 109 and < 137) < .55) return null;
        return Share(image, area, White) switch { >= .10 => true, < .025 => false, _ => null };
    }

    private static View? Lobby(Mat image)
    {
        // The two mode tabs move to the right once the group has a leaderboard.
        if (!HasBackArrow(image) || Share(image, new(1035, 12, 109, 51), White) < .17 ||
            Share(image, new(1041, 72, 218, 26), White) < .09) return null;
        int dx = Share(image, new(319, 430, 603, 49), White) > .135 ? 0 : 420;
        var tab = new Rect(588 + dx, 544, 223, 38);
        var button = new Rect(548 + dx, 604, 273, 58);
        if (Share(image, tab, Teal) > .46 && Share(image, button, Green) > .48)
            return new(Page.Classic, new(690 + dx, 562));
        if (Share(image, tab, Green) > .40 && Share(image, button, Blue) > .32)
            return new(Page.Gale, new(680 + dx, 630));
        return null;
    }

    private static bool HasBackArrow(Mat image) =>
        Share(image, new(24, 15, 74, 64), White) >= .14 &&
        Share(image, new(24, 15, 74, 64), static p => WeekendVision.Maximum(p) < 66) >= .35;

    internal static ScreenPoint? MenuBack(Mat image) =>
        PreparationVisible(image) && HasBackArrow(image) || Lobby(image).HasValue ? Back : null;

    private static bool PreparationVisible(Mat image) =>
        Share(image, new(721, 93, 100, 28), White) > .14 &&
        Share(image, new(830, 242, 190, 28), White) > .14 &&
        Share(image, new(735, 332, 62, 68), Blue) > .16 &&
        Share(image, new(910, 601, 242, 56), Blue) > .48;

    internal static ScreenPoint? FreeRelay(Mat image, WorkshopCourse course)
    {
        if (!WorkshopCourse.RelayVisible(image) ||
            Share(image, new(534, 583, 210, 30), static p => p.Item1 > 130 && p.Item2 > 192 && p.Item0 < 135) <= .45)
            return null;
        // Two candidates are centered between the usual three portrait positions.
        return course.FreeRelay(image) ?? course.FreeRelay(image, [546, 748]);
    }

    private static bool RankingVisible(Mat image) =>
        Share(image, new(343, 623, 240, 58), Yellow) > .76 &&
        Share(image, new(715, 624, 228, 55), Blue) > .72 &&
        Share(image, new(530, 43, 228, 47), White) > .08;

    private static bool ScoreVisible(Mat image) =>
        Share(image, new(905, 633, 256, 57), Yellow) > .75 &&
        Share(image, new(221, 359, 202, 83), White) > .07 &&
        Share(image, new(172, 182, 397, 85), White) > .15 &&
        Share(image, new(370, 463, 255, 27), Teal) > .85;

    private static double Share(Mat image, Rect area, Func<Vec4b, bool> matches) =>
        WeekendVision.Share(image, area, matches, step: 2);
    private static bool White(Vec4b p) => WeekendVision.Minimum(p) > 207;
    private static bool Teal(Vec4b p) => p.Item2 > p.Item1 + 16 && p.Item2 > p.Item0 + 40 && p.Item1 > 71;
    private static bool Blue(Vec4b p) => p.Item2 > p.Item1 + 14 && p.Item2 > p.Item0 + 64 && p.Item2 > 165;
    private static bool Green(Vec4b p) => p.Item1 > p.Item2 + 45 && p.Item1 > 125 && p.Item1 >= p.Item0 + 4;
    private static bool Yellow(Vec4b p) => p.Item0 > 205 && p.Item1 > 138 && p.Item0 > p.Item2 + 72;

    public void Dispose()
    {
        CheckReceipt();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        course.Dispose();
        reader.Dispose();
    }
}
