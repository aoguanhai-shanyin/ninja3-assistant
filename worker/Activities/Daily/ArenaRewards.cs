using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class ArenaRewards(string assets, OcrQueue ocr) : IActivity
{
    public static IActivity Create(string assets, OcrQueue ocr) =>
        new ArenaRewards(assets, ocr);

    private static readonly Rect Title = new(90, 0, 340, 105);
    private static readonly Rect MenuCard = new(275, 105, 330, 145);
    private static readonly Rect Stripe = new(140, 410, 735, 70);
    private const string ArenaTitle = "[竞竟][技枝]场";
    internal const string Landlady = "老板娘(?:[问問向间]|[i丨]司)[答荅]|老板娘答题";
    private const string NoReward = "(?:已经?|均已|全部已|已全部)领取|暂无(?:可领取的?)?奖励|没有可领取(?:的)?奖励|未参与竞技场|未获得排名|未达到领取条件";
    private readonly GameScreenReader reader = new(assets, freeAttempts: true, arena: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene previous;
    private FrameStamp? request;
    private long generation;
    private long sceneSince, lastDecisionAt;
    private long nextAction;
    private Task<bool>? entrancePress, tournamentExit;
    private bool opening;
    private bool pending;
    private bool claimed;
    private bool returning;

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;
    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        screen = reader.ReadMuMu(stamp, pixels, rgba);
        if (screen.Is(GameScene.Unknown) && TournamentBack(reader, rgba) is { } back)
            screen = new(stamp, GameScene.DuelArena, Back: back);
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted)
            return;
        long now = Qpc.Now;
        if (stamp.Generation != generation)
        {
            // A parked activity can resume at home after another task ran.
            // Keep receipts across ordinary loading frames and scene changes.
            if (now - lastDecisionAt >= Qpc.Milliseconds(3000))
                entrancePress = tournamentExit = null;
            generation = stamp.Generation;
            request = null;
            sceneSince = now;
        }
        lastDecisionAt = now;
        if (screen.Scene != previous)
        {
            previous = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - sceneSince > Qpc.Milliseconds(40_000))
        {
            completion.TrySetException(new InvalidOperationException("未确认竞技场结算奖励状态。"));
            return;
        }
        if (now < nextAction)
            return;
        if (screen.Is(GameScene.Home) && returning)
        {
            completion.TrySetResult();
            return;
        }
        if (screen.Find(GameControl.OpenDuelArena) is { } arenaEntrance)
        {
            // A delayed second home tap hits the tournament card on the next page.
            PressOnce(arenaEntrance, ref entrancePress);
            return;
        }
        if (screen.Is(GameScene.DuelArena) && screen.Back is { } tournamentBack)
        {
            PressOnce(tournamentBack, ref tournamentExit);
            return;
        }
        if (reader.ArenaSettlement(rgba) is { } settlement)
        {
            Tap(settlement);
            return;
        }
        if (screen.Is(GameScene.Reward) && screen.ConfirmResult is { } reward && Tap(reward))
        {
            if (pending)
            {
                pending = false;
                claimed = true;
            }
            return;
        }
        if (screen.Scene is not (GameScene.Home or GameScene.Unknown) && screen.Back is { } back && Tap(back))
            return;

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(stamp, item => request == item.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 850))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is { } confirmed && Act(confirmed.Words))
            return;
        if (request is null)
        {
            bgra.CopyTo(evidence);
            ocr.Submit(stamp, "arena-rewards", bgra);
            request = stamp;
        }

        bool Act(OcrQueue.Word[] words)
        {
            if (PreviousResult(words, evidence, bgra) is { } dismiss)
                return Tap(dismiss);
            if (Find("排名奖励规则", new(645, 130, 405, 110)) is not null)
                return Tap(new(1150, 510));

            if (Find("^排名奖励$", new(650, 82, 166, 58)) is not null &&
                Find("^第[0-9]{1,3}名排名奖励[!！]?$", new(302, 155, 313, 65), dark: true) is not null)
            {
                opening = false;
                if (!claimed && !pending && Find("^[xX×][0-9]{1,7}$", new(677, 550, 123, 62), dark: true) is { } amount &&
                    int.TryParse(amount.Text[1..], out int value) && value > 0 &&
                    ClaimButtonVisible(rgba) && OcrLabels.SameGlyphs(evidence, bgra, new(535, 562, 68, 38), 5, dark: true) &&
                    Tap(new(657, 579)))
                    return pending = true;
                return false;
            }
            if (Find("(?:竞技场|排名|每日|每周|分组)结算", new(200, 25, 880, 235)) is not null)
            {
                opening = false;
                if (claimed || Find(NoReward, new(180, 125, 910, 545)) is not null)
                {
                    pending = false;
                    claimed = true;
                    return Find("关闭|返回|确定", new(160, 480, 960, 240)) is { } close && Tap(close.Center);
                }
                if (!pending && Find("(?<![已未])领取奖励|确认领取", new(200, 490, 870, 190)) is { } claim &&
                    Tap(claim.Center))
                    return pending = true;
                return false;
            }
            bool lobby = (Find(Landlady, new(995, 63, 155, 52)) is not null &&
                Find("[竞竟]技商店", new(1150, 63, 130, 52)) is not null) ||
                (Find("观看本场最高分", new(370, 105, 300, 60)) is not null &&
                 Find("百[强強]榜", new(0, 320, 125, 100)) is not null);
            if (lobby)
            {
                bool exhausted = RankingCountdown(words, evidence, bgra) || Find(NoReward, Stripe) is not null ||
                    (Find("(?:每日|昨日|排名|排行(?:榜)?|分组|组别|每周)奖励|(?:每日|排名|竞技场)结算", Stripe) is not null &&
                     Find("[0-9]+(?:小[时時]|分钟?|秒)", new(670, 410, 185, 70)) is not null);
                if (returning || exhausted || claimed || Find("50名玩家共同参加小组赛", new(280, 415, 720, 85)) is not null)
                {
                    returning = true;
                    return Tap(new(60, 50));
                }
                if (!opening && !pending && RankEntry(rgba) is { } entry && Tap(entry))
                    return opening = true;
                return false;
            }
            if (Find("决[斗鬥]场", Title) is not null && Find(ArenaTitle, MenuCard) is { } menu)
                return Tap(returning ? new(75, 55) : menu.Center);
            return reader.Match("daily-cleanup/duel-arena-menu") is not null &&
                Tap(returning ? new(75, 55) : new(430, 400));

            OcrLabels.Hit? Find(string pattern, Rect area, bool dark = false) =>
                OcrLabels.Find(words, pattern, area).FirstOrDefault(hit =>
                    OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, dark ? 5 : 8, dark)) is
                    { Bounds.Width: > 0 } found ? found : null;
        }

        void PressOnce(ScreenPoint point, ref Task<bool>? sent)
        {
            if (sent is { IsCompleted: false } or { IsCompletedSuccessfully: true, Result: true }) return;
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Tap(point, receipt)) sent = receipt.Task;
        }

        bool Tap(ScreenPoint point, TaskCompletionSource<bool>? receipt = null)
        {
            if (!screen.TapAt(point, touch, holdMs: 70, pressed: receipt))
                return false;
            nextAction = now + Qpc.Milliseconds(650);
            return true;
        }
    }

    // The current reward and its timer move with the player's row after a race.
    internal static bool RankingCountdown(OcrQueue.Word[] words, Mat evidence, Mat current)
    {
        var label = OcrLabels.FindStable(words, evidence, current, "当前排名奖励", new(140, 165, 228, 475));
        return label is { } row && OcrLabels.FindStable(words, evidence, current,
            "[0-9]+(?:小[时時]|分钟?|秒)", new(689, row.Center.Y - 24, 169, 48)) is not null;
    }

    internal static ScreenPoint? PreviousResult(OcrQueue.Word[] words, Mat evidence, Mat current)
    {
        OcrLabels.Hit? Find(string pattern, Rect area) => OcrLabels.FindStable(words, evidence, current, pattern, area);
        if (Find("奖杯结算", new(580, 208, 172, 67)) is not null &&
            Find(@"[\u3400-\u9fff]{2,4}[组組]", new(540, 399, 140, 55)) is not null &&
            Find("第[0-9]{1,3}名", new(690, 399, 137, 55)) is not null)
            return Find("确定", new(535, 588, 220, 62))?.Center;
        if (Find("上次成绩", new(210, 52, 150, 54)) is not null &&
            Find(@"[\u3400-\u9fff]{2,4}[组組]", new(570, 49, 156, 59)) is not null)
            return Find("确定", new(530, 632, 220, 67))?.Center;
        return null;
    }

    internal static ScreenPoint? TournamentBack(GameScreenReader reader, Mat rgba)
    {
        // Custom tournaments share the large arrow with other lists. Require the
        // two-character header, info badge, selected tab and event-ID search box.
        static bool Ink(Vec4b p) => WeekendVision.Minimum(p) > 200;
        static bool Red(Vec4b p) => p.Item0 > 145 && p.Item0 - p.Item1 > 50 && p.Item0 - p.Item2 > 75;
        return WeekendVision.Share(rgba, new(260, 28, 40, 42), Ink, step: 2) is > .35 and < .55 &&
            WeekendVision.Share(rgba, new(110, 15, 136, 68), Ink, step: 2) is > .20 and < .35 &&
            WeekendVision.Share(rgba, new(650, 92, 260, 50), Red, step: 2) > .85 &&
            WeekendVision.Share(rgba, new(1053, 172, 162, 38), static p => WeekendVision.Maximum(p) < 50, step: 2) > .7 &&
            WeekendVision.Share(rgba, new(1218, 173, 51, 37), Red, step: 2) > .7 &&
            WeekendVision.Share(rgba, new(1218, 173, 51, 37), Ink, step: 2) is > .07 and < .19
                ? reader.MatchOptional("family-war/list-back") : null;
    }

    internal static unsafe ScreenPoint? RankEntry(Mat rgba)
    {
        if (CountColor(rgba, new(150, 417, 720, 10), Amber) < .8 ||
            CountColor(rgba, new(710, 427, 160, 35), Amber) < .45)
            return null;
        Span<bool> cols = stackalloc bool[160];
        Span<bool> rows = stackalloc bool[35];
        cols.Clear();
        rows.Clear();
        int white = 0;
        for (int y = 0; y < rows.Length; y++)
        {
            Vec4b* row = (Vec4b*)rgba.Ptr(y + 427);
            for (int x = 0; x < cols.Length; x++)
            {
                Vec4b pixel = row[x + 710];
                int min = Math.Min(pixel.Item0, Math.Min(pixel.Item1, pixel.Item2));
                int max = Math.Max(pixel.Item0, Math.Max(pixel.Item1, pixel.Item2));
                if (min >= 195 && max - min <= 45)
                {
                    cols[x] = rows[y] = true;
                    white++;
                }
            }
        }
        if (cols.Count(true) < 88 || rows.Count(true) is < 13 or > 26 || white > .28 * 160 * 35)
            return null;
        return new(710 + (cols.IndexOf(true) + cols.LastIndexOf(true)) / 2,
            427 + (rows.IndexOf(true) + rows.LastIndexOf(true)) / 2);

        static bool Amber(Vec4b p) => p.Item0 >= 200 && p.Item1 is >= 100 and <= 205 &&
            p.Item2 <= 85 && p.Item0 - p.Item1 >= 35;
    }

    private static bool ClaimButtonVisible(Mat rgba)
    {
        double yellow = CountColor(rgba, new(518, 546, 287, 65),
            static p => p.Item0 >= 215 && p.Item1 >= 153 && p.Item2 <= 145 && p.Item0 - p.Item2 >= 75);
        double glyphs = CountColor(rgba, new(535, 562, 68, 38),
            static p => Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) < 155);
        return yellow >= .55 && glyphs is >= .06 and <= .45;
    }

    private static unsafe double CountColor(Mat rgba, Rect region, Func<Vec4b, bool> matches)
    {
        int count = 0;
        for (int y = region.Y; y < region.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)rgba.Ptr(y);
            for (int x = region.X; x < region.Right; x++)
                if (matches(row[x])) count++;
        }
        return count / (double)(region.Width * region.Height);
    }

    public void Dispose()
    {
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
