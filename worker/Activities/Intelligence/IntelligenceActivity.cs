using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class IntelligenceActivity(string assets, OcrQueue ocr, IntelligencePortraits portraits, bool continuous,
    Action? matchFinished = null, Func<DateTimeOffset>? clock = null)
    : IActivity, IActivityCheckpoint
{
    public static IActivity Create(string assets, OcrQueue ocr, IntelligencePortraits portraits, bool continuous,
        Action? matchFinished = null, Func<DateTimeOffset>? clock = null) =>
        new IntelligenceActivity(assets, ocr, portraits, continuous, matchFinished, clock);

    private static readonly Rect Coins = new(1095, 153, 125, 38);
    private static readonly Rect Refreshes = new(1038, 562, 168, 29);
    private static readonly ScreenPoint ListTop = new(760, 177), ListBottom = new(760, 315);
    private readonly GameScreenReader reader = new(assets, navigation: true, freeAttempts: true,
        reverseBounty: true, intelligence: true);
    private readonly IReadOnlyDictionary<string, IntelligenceCard> catalog = IntelligenceStrategy.ReadCards(assets);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat small = new();
    private readonly Mat digits = new(230, 540, MatType.CV_8UC4, Scalar.White);
    private readonly Mat labels = new();
    private readonly Mat labelBinary = new();
    private readonly Mat labelDigest = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<DailyRow> rows = [];
    private readonly Dictionary<string, IntelligenceStrategy.Purchase[]> plans = new(StringComparer.Ordinal);
    private (int Shop, int Cell, string Id, int Coins, DateOnly Day, long At)? selection;
    private (int Cell, string Id, int Coins, long At)? placing;
    private FrameStamp? request;
    private GameScreen common;
    private IntelligenceScreen screen;
    private IntelligencePhase priorPhase;
    private DateOnly day;
    private DateOnly? checkedDay;
    private bool positioned;
    private bool returningFromScore;
    private bool rescanned;
    private bool leaving;
    private bool yielding;
    private DateOnly? dailyClaimed;
    private int scrolls;
    private int hallSwipes;
    private int? refreshCount;
    private int? round;
    private long generation;
    private long nextTap;
    private long lastProgress;
    private long unknownShopSince;

    private enum DailyState { Unknown, Incomplete, Claimed }
    private sealed record DailyRow(byte[] Label, DailyState State);

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => screen.Phase is IntelligencePhase.Placement or IntelligencePhase.Prepared or IntelligencePhase.Combat
        ? CaptureContext.Combat : CaptureContext.Work;
    public bool CanReceiveBountyInvite => !matching && common.IsBountyInviteCheckpoint;
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;
    public bool IsExtra => continuous && dailyClaimed == DailyProgress.GameDay(Now);
    public bool CanYield => !leaving && screen.Phase == IntelligencePhase.Lobby && checkedDay == day &&
        !matching;
    public bool Parked { get; private set; }
    private bool matching;

    public void ReturnToHome() => yielding = leaving = true;
    public void Resume() => Parked = leaving = yielding = false;

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        screen = reader.ReadIntelligence(frame, rgba, portraits, rgba: true);
        common = screen.Phase == IntelligencePhase.Unconfirmed ? reader.ReadUpright(frame, rgba) : default;
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted)
            return;
        long now = Qpc.Now;
        DateOnly today = DailyProgress.GameDay(Now);
        if (day != today)
        {
            day = today;
            ResetDaily();
        }
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            request = null;
            lastProgress = now;
        }
        if (screen.Phase != priorPhase)
        {
            priorPhase = screen.Phase;
            if (screen.Phase != IntelligencePhase.Placement)
                selection = null;
            touch.ChangeScene(frame);
            return;
        }
        if (now < nextTap)
            return;
        if (reader.DeclineTeamInvitation() is { } decline && Tap(decline))
            return;
        if (leaving)
        {
            if (common.Is(GameScene.Home))
            {
                if (yielding)
                    Parked = true;
                else
                    completion.TrySetResult();
            }
            else if (screen.Phase == IntelligencePhase.Unconfirmed && reader.IsHall())
                Tap(new(50, 45));
            else if (screen.Phase == IntelligencePhase.DailyTasks)
                Tap(screen.CloseDailyTasks);
            else if (screen.Phase == IntelligencePhase.Lobby)
                Tap(screen.ReturnToHall);
            else if (now - lastProgress > Qpc.Milliseconds(20_000))
                completion.TrySetException(new InvalidOperationException("已确认情报日常领取，未确认返回集会所。"));
            return;
        }
        switch (screen.Phase)
        {
            case IntelligencePhase.Lobby:
                if (returningFromScore)
                {
                    returningFromScore = false;
                    matchFinished?.Invoke();
                }
                hallSwipes = 0;
                lastProgress = now;
                if (checkedDay != day)
                {
                    matching = false;
                    Tap(screen.OpenDailyTasks);
                }
                else if (!MatchingOpen(Now))
                    ReturnToHome();
                else if (screen.Start is { } start && Tap(start, 1400))
                    matching = true;
                return;
            case IntelligencePhase.DailyReward:
                if (screen.Confirm is { } reward && Tap(reward))
                    ResetDaily();
                return;
            case IntelligencePhase.DailyTasks:
                if (!positioned)
                {
                    if (Swipe(ListTop, ListBottom))
                        positioned = true;
                    return;
                }
                break;
            case IntelligencePhase.Score:
                if (screen.Confirm is { } confirm && Tap(confirm, 1400))
                {
                    returningFromScore = true;
                    ResetDaily();
                }
                return;
            case IntelligencePhase.Matching:
            case IntelligencePhase.Prepared:
            case IntelligencePhase.Combat:
                lastProgress = now;
                return;
            case IntelligencePhase.Unconfirmed:
                if (common.Is(GameScene.Home))
                {
                    Tap(new(864, 612), 1250);
                    return;
                }
                if (reader.OpenIntelligence() is { } entry)
                {
                    Tap(entry, 1250);
                    return;
                }
                if (reader.IsHall() && hallSwipes < 6)
                {
                    var left = new ScreenPoint(300, 410);
                    var right = new ScreenPoint(1150, 410);
                    if (Swipe(hallSwipes < 3 ? right : left, hallSwipes < 3 ? left : right))
                        hallSwipes++;
                    return;
                }
                if (common.Back is { } back)
                {
                    Tap(back);
                    return;
                }
                break;
        }
        if (now - lastProgress > Qpc.Milliseconds(40_000))
        {
            completion.TrySetException(new InvalidOperationException("未能确认情报模拟战当前页面或任务进度。"));
            return;
        }
        if (screen.Phase is not (IntelligencePhase.Placement or IntelligencePhase.DailyTasks))
            return;

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, item => request == item.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 1100))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (screen.Phase == IntelligencePhase.Placement && result is { Region: "intelligence-wallet" } && ActOnBoard(result.Words))
            return;
        if (screen.Phase == IntelligencePhase.DailyTasks && result is { Region: "intelligence-tasks" } &&
            reader.IntelligenceTaskArea() is { } visible && ActOnTasks(result.Words, visible.Top, visible.Bottom))
            return;
        if (request is null)
        {
            bgra.CopyTo(evidence);
            if (screen.Phase == IntelligencePhase.Placement)
            {
                Magnify(Coins, 0);
                Magnify(Refreshes, 135);
                ocr.Submit(frame, "intelligence-wallet", digits);
            }
            else if (reader.IntelligenceTaskArea() is { } panel)
            {
                Rect status = new(800, panel.Top, 290, panel.Bottom - panel.Top);
                using var crop = new Mat(bgra, status);
                double zoom = Math.Min(3, FrameLoop.Height / (double)crop.Height);
                Cv2.Resize(crop, small, default, 3, zoom, InterpolationFlags.Cubic);
                ocr.Submit(frame, "intelligence-tasks", small);
            }
            request = screen.Phase == IntelligencePhase.Placement || reader.IntelligenceTaskArea() is not null ? frame : null;
        }

        bool ActOnBoard(OcrQueue.Word[] words)
        {
            if (screen.Round is not { } number || screen.Board is not { } board || screen.Shop is not { } shop)
                return false;
            if (round != number)
            {
                round = number;
                selection = null;
                placing = null;
                refreshCount = null;
                unknownShopSince = 0;
                plans.Clear();
            }
            if (!OcrLabels.SameGlyphs(evidence, bgra, Coins, 6, dark: true) ||
                Parse(@"金[币巾][:：]?([0-9]{1,3})", 0, 120) is not { } balance)
                return false;
            if (placing is { } committed)
            {
                if (committed.Coins == balance && board[committed.Cell].Card != committed.Id &&
                    now - committed.At < Qpc.Milliseconds(1600))
                    return true;
                placing = null;
            }
            if (selection is { } intent)
            {
                if (intent.Day == day && intent.Coins == balance &&
                    (shop[intent.Shop].Card == intent.Id || shop[intent.Shop].State == CardSlotState.Unknown) &&
                    screen.PlaceSelectedCard(intent.Shop, intent.Cell, touch))
                {
                    placing = (intent.Cell, intent.Id, balance, now);
                    selection = null;
                    Advance(400);
                    return true;
                }
                if (now - intent.At < Qpc.Milliseconds(1500))
                    return true;
                selection = null;
            }
            string[] cells = board.Concat(shop).Select(cell => cell.Card ?? cell.State.ToString()).ToArray();
            string Key(int coins) => string.Join(',', cells) + ":" + coins;
            string key = Key(balance);
            if (!plans.TryGetValue(key, out var plan))
            {
                plan = IntelligenceStrategy.Choose(screen, balance, catalog);
                if (plans.Count >= 8)
                    plans.Clear();
                plans[key] = plan;
                int predictedCoins = balance;
                for (int i = 0; i + 1 < plan.Length; i++)
                {
                    var move = plan[i];
                    string card = cells[board.Length + move.Shop];
                    cells[move.Cell] = card;
                    cells[board.Length + move.Shop] = nameof(CardSlotState.Empty);
                    predictedCoins -= catalog[card].Cost;
                    plans[Key(predictedCoins)] = plan[(i + 1)..];
                }
            }
            if (plan.Length > 0 && shop[plan[0].Shop].Card is { } id)
            {
                var move = plan[0];
                if (!screen.SelectCard(move.Shop, touch))
                    return false;
                selection = (move.Shop, move.Cell, id, balance, day, now);
                Advance(350);
                return true;
            }
            int? count = OcrLabels.SameGlyphs(evidence, bgra, Refreshes, 6, dark: true)
                ? Parse(@"刷新次数[:：]?([0-9]{1,2})", 130, 230) : null;
            count ??= screen.Refresh is not null ? 1 : null;
            if (balance > 0 && board.Any(cell => cell.State == CardSlotState.Empty) && !IntelligenceStrategy.SpecialWin(board, catalog))
            {
                if (shop.Any(cell => cell.State == CardSlotState.Unknown) &&
                    !shop.Any(cell => cell.Card is { } id && catalog[id].Cost <= balance))
                {
                    if (unknownShopSince == 0)
                        unknownShopSince = now;
                    if (now - unknownShopSince < Qpc.Milliseconds(1000))
                        return true;
                }
                if (count > 0 && (refreshCount is null || count < refreshCount) && Tap(screen.RefreshShop))
                {
                    unknownShopSince = 0;
                    refreshCount = count;
                    return true;
                }
            }
            return screen.Ready is { } ready && Tap(ready);

            int? Parse(string pattern, int top, int bottom)
            {
                string text = OcrLabels.Compact(string.Concat(words.Where(word => top <= word.Y && word.Y < bottom)
                    .Select(word => word.Text)));
                var match = Regex.Match(text, pattern);
                return match.Success && int.TryParse(match.Groups[1].Value, out int amount) ? amount : null;
            }
        }

        bool ActOnTasks(OcrQueue.Word[] words, int top, int bottom)
        {
            int height = bottom - top;
            if (!OcrLabels.SameGlyphs(evidence, bgra, new(800, top, 290, height), 7, dark: true))
                return false;
            double zoom = Math.Min(3, FrameLoop.Height / (double)height);
            foreach (int center in DailyTaskLabels(top, bottom))
            {
                int statusTop = Math.Max(top, center - 35);
                Rect status = new(820, statusTop, 270, Math.Min(bottom, center + 35) - statusTop);
                byte[] label = Label(new(300, center - 14, 520, 29));
                if (label.Length == 0)
                    continue;
                int slot = rows.FindIndex(row => SameLabel(row.Label, label));
                if (reader.ClaimIntelligenceReward(status) is { } claim)
                    return Tap(claim);
                string text = OcrLabels.Compact(string.Concat(words.Where(word =>
                    status.Contains(new Point(800 + word.Center.X / 3, top + (int)(word.Center.Y / zoom))))
                    .Select(word => word.Text)));
                DailyState state = DailyState.Unknown;
                if (reader.IntelligenceRewardClaimed(status) || text.Contains("已领取"))
                    state = DailyState.Claimed;
                else if (Regex.Match(text, @"([0-9]+)\/([0-9]+)") is { Success: true } ratio &&
                    int.TryParse(ratio.Groups[1].Value, out int done) &&
                    int.TryParse(ratio.Groups[2].Value, out int target) && done < target)
                    state = DailyState.Incomplete;
                else if (HasUnfilledProgressBar(status))
                    state = DailyState.Incomplete;
                if (slot < 0)
                    rows.Add(new(label, state));
                else if (state != DailyState.Unknown || rows[slot].State == DailyState.Unknown)
                    rows[slot] = new(label, state);
            }
            if (scrolls < 2 && (scrolls == 0 || rows.Count < 3))
            {
                if (Swipe(ListBottom, ListTop))
                {
                    scrolls++;
                    return true;
                }
                return false;
            }
            bool all = rows.Count == 3 && rows.All(row => row.State == DailyState.Claimed);
            if (all)
                dailyClaimed = day;
            if (all && !continuous)
            {
                leaving = true;
                return true;
            }
            if (all || rows.Any(row => row.State == DailyState.Incomplete) || continuous)
            {
                if (Tap(screen.CloseDailyTasks))
                {
                    checkedDay = day;
                    return true;
                }
                return false;
            }
            if (rescanned)
            {
                completion.TrySetException(new InvalidOperationException("两次滚动扫描后仍未确认三项情报日常进度。"));
                return true;
            }
            if (Swipe(ListTop, ListBottom))
            {
                rows.Clear();
                scrolls = 0;
                rescanned = true;
                return true;
            }
            return false;
        }

        bool Tap(ScreenPoint point, int wait = 750)
        {
            if (!screen.Tap(point, touch))
                return false;
            Advance(wait);
            return true;
        }

        bool Swipe(ScreenPoint start, ScreenPoint end)
        {
            if (!touch.Swipe(frame, start, end, durationMs: start.X == ListTop.X ? 500 : 210))
                return false;
            Advance(800);
            return true;
        }

        void Advance(int wait)
        {
            lastProgress = now;
            nextTap = now + Qpc.Milliseconds(wait);
        }
    }

    private void Magnify(Rect source, int y)
    {
        using var from = new Mat(bgra, source);
        using var to = new Mat(digits, new Rect(0, y, source.Width * 3, source.Height * 3));
        Cv2.Resize(from, to, to.Size(), interpolation: InterpolationFlags.Cubic);
    }

    private List<int> DailyTaskLabels(int top, int bottom)
    {
        // The task list scrolls between two fixed headings; its first row may be clipped or off-grid.
        int start = top + 5, end = bottom - 15;
        using var area = new Mat(rgba, new Rect(300, start, 520, end - start));
        Cv2.CvtColor(area, labels, ColorConversionCodes.RGBA2GRAY);
        Cv2.Threshold(labels, labelBinary, 119, 255, ThresholdTypes.BinaryInv);
        using var rowSums = labelBinary.Reduce(ReduceDimension.Column, ReduceTypes.Sum, MatType.CV_32S);
        var centers = new List<int>(3);
        int first = -1;
        for (int y = 0; y < end - start; y++)
        {
            if (rowSums.At<int>(y) > 6 * 255)
            {
                if (first < 0) first = y;
            }
            else if (first >= 0)
            {
                if (first > 0 && y - first is >= 16 and <= 28)
                    centers.Add(start + (first + y - 1) / 2);
                first = -1;
            }
        }
        return centers;
    }

    private unsafe bool HasUnfilledProgressBar(Rect row)
    {
        // An unfilled progress bar has a solid brown track at the right end.
        // The counter above it can be too small for Windows OCR (e.g. "2/5").
        for (int y = row.Y + 28; y + 8 < row.Bottom; y++)
        {
            bool track = true;
            for (int dy = 0; dy <= 8 && track; dy += 4)
            {
                var line = (Vec4b*)rgba.Ptr(y + dy);
                for (int x = 1052; x <= 1060; x += 4)
                {
                    Vec4b p = line[x];
                    if (Math.Abs(p.Item0 - 165) > 7 || Math.Abs(p.Item1 - 98) > 7 || Math.Abs(p.Item2 - 64) > 7)
                    {
                        track = false;
                        break;
                    }
                }
            }
            if (track)
                return true;
        }
        return false;
    }

    private unsafe byte[] Label(Rect bounds)
    {
        using var area = new Mat(rgba, bounds);
        Cv2.CvtColor(area, labels, ColorConversionCodes.RGBA2GRAY);
        Cv2.Threshold(labels, labelBinary, 119, 255, ThresholdTypes.BinaryInv);
        Rect ink = Cv2.BoundingRect(labelBinary);
        if (ink.Width == 0 || ink.Height == 0)
            return [];
        using var clipped = new Mat(labelBinary, ink);
        Cv2.Resize(clipped, labelDigest, new(200, 24), interpolation: InterpolationFlags.Nearest);
        return new ReadOnlySpan<byte>((void*)labelDigest.Data, 200 * 24).ToArray();
    }

    private static bool SameLabel(byte[] first, byte[] second)
    {
        if (first.Length == 0 || first.Length != second.Length)
            return false;
        int changed = 0, ink = 0;
        for (int i = 0; i < first.Length; i++)
        {
            if (first[i] != second[i]) changed++;
            if ((first[i] | second[i]) != 0) ink++;
        }
        return changed <= Math.Max(4, ink * .40);
    }

    private void ResetDaily()
    {
        checkedDay = null;
        positioned = false;
        rescanned = false;
        scrolls = 0;
        rows.Clear();
    }

    public static bool MatchingOpen(DateTimeOffset utc)
    {
        int hour = utc.UtcDateTime.AddHours(8).Hour;
        return hour is >= 10 and < 14 or >= 18 and < 22;
    }

    public void Dispose()
    {
        labelDigest.Dispose();
        labelBinary.Dispose();
        labels.Dispose();
        digits.Dispose();
        small.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
