using OpenCvSharp;

namespace Ninja3Worker;

// This policy is scheduled only after the other selected activities have finished.
internal sealed class RegionalBoss(string assets, OcrQueue ocr, DailyProgress progress, int bountySquad = 0,
    Action<string>? status = null, BountySquadMemory? squadMemory = null, Func<long>? clock = null)
    : IFramePolicy, IActivityCheckpoint, IDisposable
{
    private enum View { Unknown, Home, Chat, Room, Battle, Victory, Settlement, Defeat, Leave }
    private readonly GameScreenReader reader = new(assets, navigation: true, bountyBoard: true, dailyBounty: true, regionalChat: true);
    private readonly RegionalBossResultReader results = new(assets);
    private readonly RegionalWatch watch = new(assets);
    private readonly BountyBattleReader battleReader = new(assets, readGroundCoins: true);
    private readonly BountyBattle combat = new();
    private readonly TeamRoomWait roomWait = new();
    private readonly BountySquadSelection squad = new(bountySquad, ocr, status, squadMemory);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Mat rgba = new();
    private GameScreen screen;
    private BountyBattleScreen battle;
    private View view, previous;
    private ScreenPoint? confirm, decline;
    private ScreenPoint? recruitment;
    private bool regionSelected;
    private long nextTap, sceneSince, joinedAt, unconfirmedSettlementSince;
    private bool joined, fought, victory, recorded, leaveRoom, returning, reportedListening;
    private string? battleId;
    private DateOnly day;
    private int wins;

    public Task Completion => completion.Task;
    public int CaptureRate => view is View.Battle or View.Chat ? FrameLoop.FullRate : FrameLoop.MenuRate;
    public bool IsExtra => true;
    public bool CanYield => !returning && !fought && !leaveRoom && !squad.Active &&
        (view == View.Room || !joined && view is View.Home or View.Chat);
    public bool CanReceiveBountyInvite => CanYield && !joined && view is View.Home or View.Chat;
    public bool Parked { get; private set; }
    internal int Wins => wins;
    internal GameScene Scene => screen.Scene;
    public void ReturnToHome() => returning = true;
    public void Resume() => returning = Parked = false;

    public unsafe void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        recruitment = null;
        regionSelected = false;
        fixed (byte* address = pixels)
        {
            using var raw = Mat.FromPixelData(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, (nint)address);
            if (!squad.Active && !PresetConfirmation.TeamInviteButtonsVisible(pixels) &&
                RegionalBossChat.Visible(raw, rgba: true, bottomUp: true))
            {
                screen = new(frame, GameScene.Unknown);
                battle = new(frame, BountyTerrain.Unconfirmed, null);
                confirm = decline = null;
                recruitment = watch.Find(raw, out regionSelected, bottomUp: true);
                view = View.Chat;
                battleReader.Reset();
                return;
            }
            Cv2.Flip(raw, rgba, FlipMode.X);
        }
        screen = reader.ReadUpright(frame, rgba);
        screen = reader.ReadBountyDefeat(frame) ?? reader.DailyBountyScreen(screen);
        squad.Observe(frame, rgba);
        decline = reader.DeclineTeamInvitation();
        confirm = screen.ConfirmResult ?? reader.Match("result-confirm");
        bool defeat = results.Defeat(rgba) || screen.Is(GameScene.BountyDefeat);
        bool success = !defeat && results.Victory(rgba);
        battle = screen.Scene is GameScene.Unknown or GameScene.Battle
            ? battleReader.Read(frame, rgba) : new(frame, BountyTerrain.Unconfirmed, null);
        view = defeat ? View.Defeat : success ? View.Victory :
            screen.Is(GameScene.BountyLeaveRoom) ? View.Leave :
            screen.Is(GameScene.Settlement) || confirm is not null && !battle.Active ? View.Settlement :
            screen.Is(GameScene.TeamRoom) ? View.Room : battle.Active ? View.Battle :
            screen.Is(GameScene.Home) ? View.Home : View.Unknown;
        if (view == View.Battle) screen = screen with { Scene = GameScene.Battle };
        if (view is View.Victory or View.Settlement) screen = screen with { Scene = GameScene.Settlement };
        if (view is View.Home or View.Chat or View.Room or View.Settlement or View.Defeat)
            battleReader.Reset();
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || Parked) return;
        long now = clock?.Invoke() ?? Qpc.Now;
        if (sceneSince == 0) sceneSince = now;
        if (view is View.Victory or View.Settlement && confirm is null)
        {
            if (unconfirmedSettlementSince == 0) unconfirmedSettlementSince = now;
        }
        else unconfirmedSettlementSince = 0;
        DateOnly today = DailyProgress.GameDay(DateTimeOffset.UtcNow);
        if (day != today)
        {
            day = today;
            wins = progress.ReadRegionalBossWins(today);
        }
        if (joined && view == View.Battle && !fought)
        {
            fought = true;
            battleId = Guid.NewGuid().ToString("N");
            status?.Invoke($"地区首领已入战，今日成功 {wins}/10。");
        }
        if (joined && fought && view == View.Victory) victory = true;
        if (view == View.Defeat) victory = false;
        if (view != previous)
        {
            previous = view;
            sceneSince = now;
            if (view != View.Chat) reportedListening = false;
            touch.ChangeScene(frame);
            return;
        }
        if (decline is { } reject)
        {
            combat.Update(new(frame, BountyTerrain.Unconfirmed, null), touch);
            Tap(reject);
            return;
        }
        if (view == View.Battle)
        {
            // Entry through a currently available regional recruitment card is mandatory.
            if (joined && !leaveRoom) combat.Update(battle, touch, hud: rgba);
            return;
        }
        combat.Update(new(frame, BountyTerrain.Unconfirmed, null), touch);
        if (squad.Active && squad.Update(screen, touch)) return;
        // Regional watching never queues OCR or scans unrelated menus/battle objects.
        // A new recruitment is acted on in the same frame, without the tab-navigation cooldown.
        if (view == View.Chat)
        {
            if (returning || leaveRoom || wins >= DailyProgress.RegionalBossDailyLimit)
            {
                Tap(new(1210, 450));
                return;
            }
            if (joined)
            {
                if (now - joinedAt >= Qpc.Milliseconds(6000)) ResetRound();
                return;
            }
            if (!regionSelected)
                Tap(RegionalWatch.RegionTab, 900);
            else if (recruitment is { } join && screen.TapAt(join, touch, holdMs: 65))
            {
                joined = true;
                joinedAt = now;
                squad.Reset();
                reportedListening = false;
                status?.Invoke($"已点击地区首领队伍，等待房间确认（今日 {wins}/10）。");
            }
            else if (!reportedListening)
            {
                status?.Invoke($"正在地区频道持续监听首领招募，出现可加入队伍即尝试加入（今日成功 {wins}/10）。");
                reportedListening = true;
            }
            return;
        }
        if (now < nextTap) return;

        if (view is View.Victory or View.Settlement)
        {
            if (confirm is null && now - unconfirmedSettlementSince >= Qpc.Milliseconds(15_000))
                throw new InvalidOperationException("地区首领结算持续十五秒未找到确认按钮，保留今日已成功结算次数。");
            if (joined && fought && victory && !recorded && battleId is { } id && confirm is not null)
            {
                // Save at the successful settlement, including if this round crossed 05:00.
                DateOnly settledDay = DailyProgress.GameDay(DateTimeOffset.UtcNow);
                progress.ConfirmRegionalBossWin(settledDay, id);
                wins = progress.ReadRegionalBossWins(settledDay);
                day = settledDay;
                recorded = true;
                status?.Invoke($"地区首领成功结算，今日 {wins}/10。");
            }
            if (confirm is { } ok && Tap(ok, 1100)) leaveRoom = true;
            return;
        }
        if (view == View.Defeat)
        {
            if (Tap(screen.ConfirmResult ?? reader.Match("bounty-daily/defeat-confirm"), 1100)) leaveRoom = true;
            return;
        }
        if (view == View.Leave)
        {
            if (Tap(new(810, 525), 1000)) ResetRound();
            return;
        }
        if (view == View.Room)
        {
            if (joined) roomWait.Enter(now);
            if (leaveRoom || returning || wins >= DailyProgress.RegionalBossDailyLimit || !joined ||
                roomWait.Expired(now))
            {
                leaveRoom = true;
                Tap(new(65, 50));
                return;
            }
            if (squad.Enabled && !squad.Confirmed)
            {
                squad.Begin();
                return;
            }
            roomWait.TryReady(screen, touch, screen.Ready, now);
            return;
        }
        if (view == View.Home)
        {
            if (joined || leaveRoom) ResetRound();
            if (returning) { Parked = true; return; }
            if (wins >= DailyProgress.RegionalBossDailyLimit) { completion.TrySetResult(); return; }
            Tap(reader.Match("regional-boss/home-chat"), 1000);
            return;
        }
        if (screen.Scene is GameScene.Hall or GameScene.BountyMenu or GameScene.BountyOrders or GameScene.DailyBounty)
        {
            Tap(new(65, 50));
            return;
        }
        if (sceneSince != 0 && now - sceneSince > Qpc.Milliseconds(joined ? 90_000 : 30_000))
            throw new InvalidOperationException("地区首领未能确认下一画面，保留今日已成功结算次数。");

        bool Tap(ScreenPoint? point, int wait = 700)
        {
            if (point is not { } p || now < nextTap || !screen.TapAt(p, touch, holdMs: 65)) return false;
            nextTap = now + Qpc.Milliseconds(wait);
            return true;
        }
    }

    private void ResetRound()
    {
        joined = fought = victory = recorded = leaveRoom = false;
        reportedListening = false;
        battleId = null;
        joinedAt = 0;
        roomWait.Reset();
        squad.Reset();
        battleReader.Reset();
    }

    public void Dispose()
    {
        watch.Dispose();
        results.Dispose();
        squad.Dispose();
        battleReader.Dispose();
        reader.Dispose();
        rgba.Dispose();
    }
}

internal static class RegionalBossChat
{
    public static readonly Rect Area = new(0, 0, 733, 720);
    internal readonly record struct Reading(ScreenPoint? RegionTab, bool RegionSelected, ScreenPoint? Join);

    public static bool Visible(Mat image, bool rgba = false, bool bottomUp = false)
    {
        int last = image.Rows - 1;
        int cream = 0;
        foreach (int y in (ReadOnlySpan<int>)[110, 230, 400, 590])
            if (Cream(image.At<Vec4b>(bottomUp ? last - y : y, 3), rgba)) cream++;
        if (cream < 3) return false;
        int blue = 0, first = bottomUp ? last - 20 : 20, second = bottomUp ? last - 55 : 55;
        foreach (int x in (ReadOnlySpan<int>)[90, 275, 460, 640])
            if ((Blue(image.At<Vec4b>(first, x), rgba) || Blue(image.At<Vec4b>(second, x), rgba)) && ++blue == 2)
                return true;
        return false;
    }

    public static Reading Read(OcrQueue.Word[] words, Mat evidence, Mat current, bool oni = false)
    {
        if (evidence.Empty() || current.Empty()) return default;
        OcrLabels.Hit[] Hits(string pattern, Rect area) => OcrLabels.Find(words, pattern, area)
            .Where(hit => OcrLabels.SameGlyphs(evidence, current, hit.Bounds, dark: true)).ToArray();
        Rect tabs = new(0, 8, 733, 61);
        if (Hits("私聊|家族|竞技场", tabs).Length < 2) return default;
        var regions = Hits("[\\p{IsCJKUnifiedIdeographs}]{2,7}(?:省|市|自治区)|地区", new(550, 8, 183, 61));
        if (regions.Length == 0) return default;
        OcrLabels.Hit region = regions[^1];
        // The OCR box can extend above the tab; sample its known background band instead.
        bool selected = Cream(current.At<Vec4b>(20, region.Center.X));
        if (!selected) return new(region.Center, false, null);
        Rect messages = new(0, 70, 733, 575);
        var titles = Hits(oni ? "讨伐鬼族|鬼族全明星" : "首领关卡", messages);
        foreach (OcrLabels.Hit join in Hits("加入队伍", messages).Reverse())
        {
            if (!GoldButton(current, join.Bounds)) continue;
            var title = titles.Where(title => title.Bounds.Y < join.Bounds.Y &&
                join.Bounds.Y - title.Bounds.Y < 230 && Math.Abs(title.Center.X - join.Center.X) < 430)
                .OrderByDescending(title => title.Bounds.Y).Select(title => (OcrLabels.Hit?)title).FirstOrDefault();
            if (title is not { } header) continue;
            Rect card = new(Math.Max(0, join.Bounds.X - 500), header.Bounds.Y,
                Math.Min(733, join.Bounds.Right + 20) - Math.Max(0, join.Bounds.X - 500),
                Math.Min(645, join.Bounds.Bottom + 20) - header.Bounds.Y);
            if (Hits("超时失效|已失效|队伍已满|已解散", card).Length != 0) continue;
            Rect numbers = new(card.X, Math.Max(header.Bounds.Bottom, join.Bounds.Y - 30), card.Width,
                Math.Min(645, join.Bounds.Bottom + 25) - Math.Max(header.Bounds.Bottom, join.Bounds.Y - 30));
            if (oni && Hits("(?:3|三)星|鬼族全明星", card).Length == 0) continue;
            if (Hits(oni ? "队伍人数[:：]?[12][/／]3" : "队伍人数[:：]?[1-4][/／]5", numbers).Length != 0)
                return new(region.Center, true, join.Center);
        }
        return new(region.Center, true, null);
    }

    private static bool Cream(Vec4b color, bool rgba = false) =>
        color[rgba ? 0 : 2] > 210 && color.Item1 > 200 && color[rgba ? 2 : 0] > 160;

    private static bool Blue(Vec4b color, bool rgba) => color[rgba ? 2 : 0] is >= 110 and <= 155 &&
        color.Item1 is >= 75 and <= 120 && color[rgba ? 0 : 2] is >= 50 and <= 105 &&
        color[rgba ? 2 : 0] - color.Item1 >= 25 && color.Item1 - color[rgba ? 0 : 2] >= 10;

    private static bool GoldButton(Mat image, Rect text)
    {
        Rect box = new(Math.Max(0, text.X - 12), Math.Max(70, text.Y - 7),
            Math.Min(image.Width, text.Right + 12) - Math.Max(0, text.X - 12),
            Math.Min(image.Height, text.Bottom + 7) - Math.Max(70, text.Y - 7));
        int gold = 0, samples = 0;
        for (int y = box.Y; y < box.Bottom; y += 3)
            for (int x = box.X; x < box.Right; x += 3)
            {
                Vec4b color = image.At<Vec4b>(y, x);
                if (color.Item2 > 200 && color.Item1 > 140 && color.Item0 < 145) gold++;
                samples++;
            }
        return samples != 0 && gold > samples / 4;
    }
}

// The shared victory wording is reused without the training-specific boss-name templates.
internal sealed class RegionalBossResultReader : IDisposable
{
    private readonly Mat[] victory;
    private readonly Mat defeat;
    private readonly Mat gray = new(), scores = new();

    public RegionalBossResultReader(string assets)
    {
        using var original = Cv2.ImRead(Path.Combine(assets, "hayabusa-victory.png"), ImreadModes.Grayscale);
        defeat = Cv2.ImRead(Path.Combine(assets, "hayabusa-defeat.png"), ImreadModes.Grayscale);
        if (original.Empty() || defeat.Empty()) throw new InvalidDataException("缺少首领成功或失败结算模板。");
        victory = new[] { 1d, .85, 1.15 }.Select(scale => original.Resize(default, scale, scale)).ToArray();
    }

    public bool Victory(Mat rgba)
    {
        Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        using var patch = new Mat(gray, new Rect(300, 180, 800, 400));
        return victory.Any(template => Matches(patch, template, .90));
    }

    public bool Defeat(Mat rgba)
    {
        Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        using var patch = new Mat(gray, new Rect(350, 10, 600, 200));
        return Matches(patch, defeat, .94);
    }

    private bool Matches(Mat patch, Mat template, double threshold)
    {
        if (template.Width > patch.Width || template.Height > patch.Height) return false;
        Cv2.MatchTemplate(patch, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score);
        return score >= threshold;
    }

    public void Dispose()
    {
        foreach (var image in victory) image.Dispose();
        defeat.Dispose();
        gray.Dispose();
        scores.Dispose();
    }
}
