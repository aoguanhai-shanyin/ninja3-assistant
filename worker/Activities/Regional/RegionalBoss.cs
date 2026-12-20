using OpenCvSharp;

namespace Ninja3Worker;

// This policy is scheduled only after the other selected activities have finished.
internal sealed class RegionalBoss(string assets, DailyProgress progress,
    Action<string>? status = null, Func<long>? clock = null,
    int joinInterval = 30)
    : IActivity, IActivityCheckpoint
{
    public static IActivity Create(string assets, DailyProgress progress,
        Action<string>? status = null, Func<long>? clock = null,
        int joinInterval = 30) =>
        new RegionalBoss(assets, progress, status, clock, joinInterval);

    private const int JoinHandoffGraceMs = 5000;
    private const int JoinResponseTimeoutMs = 5000;
    private const int JoinFinger = 3;
    private const int IdleWatchRate = 30;
    private const int BattleHudGraceMs = 120;
    private enum View { Unknown, Home, Chat, Room, Battle, Victory, Settlement, Reward, Defeat, Leave }
    private enum RoundOutcome { Unknown, Victory, Defeat }
    private readonly record struct Recruitment(ScreenPoint Point, RecruitmentIdentity Identity);
    private readonly record struct RecruitmentIdentity(int Content, int? Time)
    {
        public bool Matches(RecruitmentIdentity other) =>
            Content == other.Content && (Time is null || other.Time is null || Time == other.Time);
    }
    private readonly GameScreenReader reader = new(assets, navigation: true, bountyBoard: true, dailyBounty: true,
        regionalChat: true, rewardSplash: true);
    private readonly RegionalBossResultReader results = new(assets);
    private readonly RegionalWatch watch = new(assets);
    private readonly BountyBattleReader battleReader = new(assets, readGroundCoins: true);
    private readonly BountyBattle combat = new(assets: assets);
    private readonly TeamRoomWait roomWait = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Mat rgba = new();
    private GameScreen screen;
    private BountyBattleScreen battle;
    private View view, previous;
    private ScreenPoint? confirm, decline;
    private Recruitment? recruitment;
    private RecruitmentIdentity? pendingRecruitment;
    private bool admissionReported;
    private readonly List<RecruitmentIdentity> unavailableRecruitments = [];
    private JoinFeedback joinFeedback;
    private bool regionSelected;
    private long nextTap, sceneSince, joinStartedAt, lastJoinTap, unconfirmedSettlementSince;
    private bool joined, fought, recorded, leaveRoom, returning, reportedListening;
    private RoundOutcome outcome;
    private long? lastBattleHudAt;
    internal bool BattleOwnsFrames => lastBattleHudAt.HasValue;
    private string? battleId;
    private DateOnly day;
    private int wins;

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => view switch
    {
        View.Chat when regionSelected && recruitment is null && pendingRecruitment is null &&
            joinFeedback == JoinFeedback.None => CaptureContext.RegionalWatch,
        View.Chat => CaptureContext.Responsive,
        View.Battle => CaptureContext.Combat,
        _ => CaptureContext.Work
    };
    public int CaptureRate => CaptureMode switch
    {
        CaptureContext.RegionalWatch => IdleWatchRate,
        CaptureContext.Work => FrameLoop.MenuRate,
        _ => FrameLoop.FullRate
    };
    public bool IsExtra => true;
    public bool CanYield => !returning && !fought && !leaveRoom &&
        (view == View.Room || !joined && view is View.Home or View.Chat &&
            (pendingRecruitment is null || (clock?.Invoke() ?? Qpc.Now) - joinStartedAt >= Qpc.Milliseconds(JoinHandoffGraceMs)));
    public bool CanReceiveBountyInvite => CanYield && !joined && pendingRecruitment is null && view is View.Home or View.Chat;
    public bool Parked { get; private set; }
    internal int Wins => wins;
    internal GameScene Scene => screen.Scene;
    public void ReturnToHome() => returning = true;
    public void Resume() => returning = Parked = false;

    public unsafe void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        recruitment = null;
        regionSelected = false;
        bool checkFeedback = pendingRecruitment is not null || joinFeedback != JoinFeedback.None;
        joinFeedback = JoinFeedback.None;
        bool invitation = PresetConfirmation.TeamInviteButtonsVisible(pixels);
        fixed (byte* address = pixels)
        {
            using var raw = Mat.FromPixelData(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, (nint)address);
            if (!invitation &&
                RegionalBossChat.Visible(raw, rgba: true, bottomUp: true))
            {
                screen = new(frame, GameScene.Unknown);
                battle = new(frame, BountyTerrain.Unconfirmed, null);
                confirm = decline = null;
                // RegionalWatch returns the newest (lowest) card first, even when the old one is still visible.
                foreach (var hit in watch.FindRecruitments(raw, out regionSelected, bottomUp: true))
                {
                    var card = new Recruitment(hit.Button, ReadRecruitmentIdentity(raw, hit.Title));
                    if (WasUnavailable(card.Identity)) continue;
                    recruitment = card;
                    break;
                }
                if (checkFeedback || recruitment is not null)
                    joinFeedback = reader.ReadRegionalJoinFeedback(raw,
                        includeBountyFeedback: checkFeedback, bottomUp: true);
                view = View.Chat;
                lastBattleHudAt = null;
                battleReader.Reset();
                return;
            }
            Cv2.Flip(raw, rgba, FlipMode.X);
        }
        if (!invitation && reader.ReadRewardSplash(frame, rgba) is { } reward)
        {
            // The popup can appear without a separate victory page, over a fading battle HUD.
            screen = reward;
            confirm = reward.ConfirmResult;
            decline = null;
            view = View.Reward;
            lastBattleHudAt = null;
            battleReader.Reset();
            return;
        }
        if (lastBattleHudAt is { } lastHud && !invitation &&
            !PresetSwitch.IsVisible(rgba, rgba: true) && ContinueBattle(frame, lastHud))
            return;

        lastBattleHudAt = null;
        screen = reader.ReadUpright(frame, rgba, out var frameGray);
        var bountyDefeat = frameGray is not null ? reader.ReadBountyDefeat(frame) : null;
        bool defeat = frameGray is not null && (bountyDefeat is not null || results.Defeat(rgba, frameGray));
        confirm = frameGray is null ? null : defeat
            ? bountyDefeat?.ConfirmResult ?? reader.Match("bounty-daily/defeat-confirm")
            : reader.Match("result-confirm");
        var bountyVictory = frameGray is not null && !defeat ? reader.ReadBountyVictory(frame, confirm) : null;
        screen = bountyDefeat ?? bountyVictory ?? reader.DailyBountyScreen(screen);
        decline = frameGray is null ? null : reader.DeclineTeamInvitation();
        bool success = frameGray is not null && !defeat && (bountyVictory is not null || results.Victory(rgba, frameGray));
        battle = screen.Scene is GameScene.Unknown or GameScene.Battle
            ? battleReader.Read(frame, rgba, frameGray) : new(frame, BountyTerrain.Unconfirmed, null);
        view = defeat ? View.Defeat : success ? View.Victory :
            screen.Is(GameScene.BountyLeaveRoom) ? View.Leave :
            screen.Is(GameScene.Settlement) || confirm is not null && !battle.Active ? View.Settlement :
            screen.Is(GameScene.TeamRoom) ? View.Room : battle.Active ? View.Battle :
            screen.Is(GameScene.Home) ? View.Home : View.Unknown;
        if (checkFeedback && view == View.Unknown)
            joinFeedback = reader.ReadRegionalJoinFeedback(rgba);
        if (view == View.Battle) screen = screen with { Scene = GameScene.Battle };
        if (view is View.Victory or View.Settlement) screen = screen with { Scene = GameScene.Settlement };
        if (view == View.Defeat) screen = screen with { Scene = GameScene.BountyDefeat };
        if (view is View.Home or View.Chat or View.Room or View.Settlement or View.Defeat)
            battleReader.Reset();
    }

    private bool ContinueBattle(FrameStamp frame, long lastHud)
    {
        // Retain the existing settlement readers, including generic banners. In battle we skip
        // room, lobby, shop and navigation recognition, not the terminal/interrupt guards.
        Mat frameGray = reader.PrepareUprightGray(rgba);
        if (reader.DeclineTeamInvitation() is not null || reader.Match("startup-network") is not null ||
            reader.ReadBountyDefeat(frame) is not null || reader.IsBountySettlement() ||
            reader.Match("result-title") is not null && reader.Match("result-confirm") is not null ||
            results.Defeat(rgba, frameGray) || results.Victory(rgba, frameGray))
            return false;

        var current = battleReader.Read(frame, rgba, frameGray);
        long at = clock?.Invoke() ?? frame.CapturedAt;
        if (!current.Active && at - lastHud >= Qpc.Milliseconds(BattleHudGraceMs))
            return false;

        // Briefly retain the capture mode, but pass an unconfirmed HUD to combat so it
        // cancels movement and skills instead of replaying the last frame's actions.
        if (current.Active) lastBattleHudAt = at;
        screen = new(frame, GameScene.Battle);
        view = View.Battle;
        battle = current;
        confirm = decline = null;
        return true;
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || Parked) return;
        long now = clock?.Invoke() ?? Qpc.Now;
        if (sceneSince == 0) sceneSince = now;
        if (view is View.Victory or View.Settlement or View.Defeat && confirm is null)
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
        if (pendingRecruitment is { } attempted)
        {
            bool differentCard = recruitment is { } next && !attempted.Matches(next.Identity);
            bool failed = joinFeedback is JoinFeedback.Unavailable or JoinFeedback.RoomFailed;
            if (view is View.Room or View.Battle)
            {
                joined = true;
                ClearAttempt();
            }
            else if (joinFeedback == JoinFeedback.Joined && !admissionReported)
            {
                touch.Revoke(frame, JoinFinger);
                admissionReported = true;
                lastJoinTap = now;
                status?.Invoke("地区首领提示加入成功，等待确认房间。");
            }
            else if (!admissionReported && (failed || differentCard))
            {
                unavailableRecruitments.Add(attempted);
                ClearAttempt();
                if (failed)
                    status?.Invoke(joinFeedback == JoinFeedback.RoomFailed
                        ? "加入多人战房间失败，停止尝试该条地区首领招募。"
                        : "地区首领出现非满员提示，停止尝试该条招募。");
            }
            else if (view == View.Chat && (admissionReported || recruitment is null) &&
                now - lastJoinTap >= Qpc.Milliseconds(JoinResponseTimeoutMs))
            {
                touch.Revoke(frame, JoinFinger);
                unavailableRecruitments.Add(attempted);
                ClearAttempt();
                recruitment = null;
                status?.Invoke("地区首领未确认进房，停止尝试该条招募，继续监听。");
            }
        }
        if (joined && view == View.Battle && !fought)
        {
            fought = true;
            battleId = Guid.NewGuid().ToString("N");
            status?.Invoke($"地区首领已入战，今日成功 {wins}/10。");
        }
        if (joined && fought && outcome != RoundOutcome.Victory && !leaveRoom && view == View.Battle && decline is null && battle.Active)
            lastBattleHudAt = clock?.Invoke() ?? frame.CapturedAt;
        if (joined && fought && view == View.Victory) outcome = RoundOutcome.Victory;
        if (view == View.Defeat) outcome = RoundOutcome.Defeat;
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
        // Act on the current card without waiting for OCR or the tab-navigation cooldown.
        if (view == View.Chat)
        {
            if (leaveRoom) ResetRound();
            bool canJoin = regionSelected && !returning && wins < DailyProgress.RegionalBossDailyLimit &&
                !joined && !admissionReported && recruitment is not null &&
                joinFeedback is JoinFeedback.None or JoinFeedback.RoomFull;
            if (!canJoin) touch.StopRepeatedTaps(frame);
            if (returning || wins >= DailyProgress.RegionalBossDailyLimit)
            {
                Tap(new(1210, 450));
                return;
            }
            if (joined)
            {
                if (now - lastJoinTap >= Qpc.Milliseconds(6000)) ResetRound();
                return;
            }
            if (!regionSelected)
                Tap(RegionalWatch.RegionTab, 900);
            else if (canJoin && recruitment is { } card)
            {
                if (!touch.RepeatTap(frame, JoinFinger, card.Point, joinInterval))
                {
                    touch.StopRepeatedTaps(frame);
                    return;
                }
                lastJoinTap = now;
                if (pendingRecruitment is null)
                {
                    joinStartedAt = now;
                    pendingRecruitment = card.Identity;
                    reportedListening = false;
                    status?.Invoke($"正在抢地区首领队伍，等待房间确认（今日 {wins}/10）。");
                }
            }
            else if (pendingRecruitment is null && !reportedListening)
            {
                status?.Invoke($"正在地区频道持续监听首领招募，出现可加入队伍即尝试加入（今日成功 {wins}/10）。");
                reportedListening = true;
            }
            return;
        }
        if (now < nextTap) return;

        if (unconfirmedSettlementSince != 0 && now - unconfirmedSettlementSince >= Qpc.Milliseconds(15_000))
            throw new InvalidOperationException("地区首领结算持续十五秒未找到确认按钮，保留今日已成功结算次数。");
        if (view is View.Victory or View.Settlement or View.Reward)
        {
            bool successful = outcome == RoundOutcome.Victory || view == View.Reward && outcome == RoundOutcome.Unknown;
            if (joined && fought && successful && !recorded && battleId is { } id && confirm is not null)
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
            if (Tap(confirm, 1100) && !leaveRoom)
            {
                leaveRoom = true;
                status?.Invoke($"地区首领挑战失败，返回后继续监听（今日成功 {wins}/10）。");
            }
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
            roomWait.TryReady(screen, touch, screen.Ready, now);
            return;
        }
        if (view == View.Home)
        {
            if (joined || pendingRecruitment is not null || leaveRoom) ResetRound();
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
        if (sceneSince != 0 && now - sceneSince > Qpc.Milliseconds(joined || pendingRecruitment is not null ? 90_000 : 30_000))
            throw new InvalidOperationException("地区首领未能确认下一画面，保留今日已成功结算次数。");

        bool Tap(ScreenPoint? point, int wait = 700)
        {
            if (point is not { } p || now < nextTap || !screen.TapAt(p, touch, holdMs: 65)) return false;
            nextTap = now + Qpc.Milliseconds(wait);
            return true;
        }
    }

    private static unsafe RecruitmentIdentity ReadRecruitmentIdentity(Mat raw, ScreenPoint title)
    {
        // The sender and boss portrait travel with the card. Ignore player count, the button and
        // toast area, which can all change while attempting to join the same team.
        var hash = new HashCode();
        byte* pixels = (byte*)raw.Data;
        long stride = raw.Step();
        // Animated profile borders reach the left edge of the sender's first character.
        Add(ref hash, 112, 206, -62, -38);
        Add(ref hash, 138, 232, -15, 70);
        // A centered toast can cover the timestamp. When obscured, compare the sender and boss only.
        var time = new HashCode();
        bool timeVisible = title.Y >= 132 && Cream(641, -51) && Cream(698, -51);
        if (timeVisible) Add(ref time, 645, 694, -62, -38);
        return new(hash.ToHashCode(), timeVisible ? time.ToHashCode() : null);

        bool Cream(int x, int offset)
        {
            var pixel = ((Vec4b*)(pixels + (FrameLoop.Height - 1 - title.Y - offset) * stride))[x];
            return pixel.Item0 > 210 && pixel.Item1 > 200 && pixel.Item2 > 160;
        }

        void Add(ref HashCode key, int left, int right, int top, int bottom)
        {
            for (int offset = top; offset < bottom; offset += 2)
            {
                int y = title.Y + offset;
                if (y < 70 || y >= 645) continue;
                var row = (Vec4b*)(pixels + (FrameLoop.Height - 1 - y) * stride);
                for (int x = left; x < right; x += 2)
                {
                    var pixel = row[x];
                    key.Add(pixel.Item0 | pixel.Item1 << 8 | pixel.Item2 << 16);
                }
            }
        }
    }

    private void ClearAttempt()
    {
        pendingRecruitment = null;
        admissionReported = false;
    }

    private bool WasUnavailable(RecruitmentIdentity identity) => unavailableRecruitments.Any(identity.Matches);

    private void ResetRound()
    {
        ClearAttempt();
        joined = fought = recorded = leaveRoom = false;
        outcome = RoundOutcome.Unknown;
        lastBattleHudAt = null;
        reportedListening = false;
        battleId = null;
        lastJoinTap = 0;
        roomWait.Reset();
        battleReader.Reset();
    }

    public void Dispose()
    {
        watch.Dispose();
        results.Dispose();
        battleReader.Dispose();
        combat.Dispose();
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
    private const int Block = 5;
    private readonly Banner[] victory, defeat;
    private readonly Mat gray = new(), scores = new(), small = new();

    public RegionalBossResultReader(string assets)
    {
        using var original = Cv2.ImRead(Path.Combine(assets, "hayabusa-victory.png"), ImreadModes.Grayscale);
        var failed = Cv2.ImRead(Path.Combine(assets, "hayabusa-defeat.png"), ImreadModes.Grayscale);
        if (original.Empty() || failed.Empty()) throw new InvalidDataException("缺少首领成功或失败结算模板。");
        defeat = [new(failed)];
        victory = new[] { 1d, .85, 1.15 }.Select(scale => new Banner(original.Resize(default, scale, scale))).ToArray();
    }

    public bool Victory(Mat rgba, Mat? frameGray = null) =>
        Read(rgba, frameGray, new Rect(300, 180, 800, 400), victory, .90);

    public bool Defeat(Mat rgba, Mat? frameGray = null) =>
        Read(rgba, frameGray, new Rect(350, 10, 600, 200), defeat, .94);

    private bool Read(Mat rgba, Mat? frameGray, Rect area, Banner[] banners, double threshold)
    {
        if (frameGray is null) Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        using var patch = new Mat(frameGray ?? gray, area);
        TemplatePreview.Prepare(patch, small, Block);
        var bounds = new Rect(0, 0, area.Width, area.Height);
        foreach (var banner in banners)
        {
            if (banner.Image.Width > area.Width || banner.Image.Height > area.Height ||
                !banner.Preview.MayMatch(small, bounds, scores, threshold)) continue;
            Cv2.MatchTemplate(patch, banner.Image, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double score);
            if (score >= threshold) return true;
        }
        return false;
    }

    private sealed class Banner(Mat image) : IDisposable
    {
        internal readonly Mat Image = image;
        internal readonly TemplatePreview Preview = new(image, Block);

        public void Dispose()
        {
            Preview.Dispose();
            Image.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var image in victory) image.Dispose();
        foreach (var image in defeat) image.Dispose();
        gray.Dispose();
        scores.Dispose();
        small.Dispose();
    }
}
