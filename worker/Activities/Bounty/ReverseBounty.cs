using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class ReverseBounty(string assets, BountyBadgeMatcher rank, HayabusaVisionSession vision,
    int joinInterval, Action onSettlement, OcrQueue ocr) : IReverseBounty
{
    public static IReverseBounty Create(string assets, BountyBadgeMatcher rank, HayabusaVisionSession vision,
        int joinInterval, Action onSettlement, OcrQueue ocr) =>
        new ReverseBounty(assets, rank, vision, joinInterval, onSettlement, ocr);

    private readonly GameScreenReader reader = new(assets, navigation: true, player: vision.Player,
        bountyBoard: true, reverseBounty: true, dailyBounty: true, attacks: vision.Attacks, bossOnly: true);
    private readonly BountyBattleReader battleReader = new(assets, readGroundCoins: true);
    private readonly BountyBattle combat = new(assets: assets);
    private readonly Mat rgba = new();
    private readonly Mat roomReward = new(), rewardEvidence = new();
    private FrameStamp? rewardRequest;
    private long nextRewardRead;
    private DateOnly? rewardLimitDay;
    private GameScreen screen;
    private BountyBoard? board;
    private BountyBattleScreen battle;
    private ScreenPoint? decline;
    private ScreenPoint? reverseEntry;
    private GameScene previous = GameScene.Unknown;
    private long lastAction;
    private readonly TeamBoardJoin boardJoin = new(joinInterval);
    private long sceneSince;
    private long joinedAt;
    private long settlementAt;
    private int hallSwipes;
    private bool joined;
    private bool fought;
    private bool returning;

    public bool CanYield => !returning && !joined && screen.Scene is
        GameScene.Home or GameScene.Hall or GameScene.ReverseBountyMenu or GameScene.BountyBoard;
    public bool IsExtra => true;
    public bool Parked { get; private set; }
    public void ReturnToHome() => returning = true;
    public void Resume()
    {
        returning = Parked = false;
        boardJoin.Reset();
        lastAction = sceneSince = 0;
    }

    public CaptureContext CaptureMode => screen.Scene switch
    {
        GameScene.BountyBoard => CaptureContext.RegionalWatch,
        GameScene.TeamRoom or GameScene.Unknown when joined && !fought &&
            Qpc.Now - joinedAt < Qpc.Milliseconds(8500) &&
            (!screen.Is(GameScene.TeamRoom) || screen.Ready is not null) => CaptureContext.Responsive,
        GameScene.Battle => CaptureContext.Combat,
        _ => CaptureContext.Work
    };

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        if (screen.Is(GameScene.BountyBoard) && !returning &&
            reader.ReadLiveBountyBoard(stamp, pixels, rank, reverse: true, boardJoin.CheckRefreshOnCard) is { } live)
        {
            screen = new(stamp, GameScene.BountyBoard);
            board = live;
            decline = reverseEntry = null;
            return;
        }
        GameScreenReader.CopyUpright(pixels, rgba);
        reader.PrepareUprightGray(rgba);
        decline = reader.DeclineTeamInvitation();
        screen = (joined && !fought && decline is null ? reader.ReadVerifiedSRoom(stamp) : null)
            ?? reader.ReadPreparedUpright(stamp, rgba);
        reverseEntry = decline is null && screen.Is(GameScene.Unknown) ? reader.OpenReverseBounty() : null;
        if (reverseEntry is not null)
            screen = screen with { Scene = GameScene.ReverseBountyMenu };
        else if (screen.Is(GameScene.Unknown) && reader.IsHall())
            screen = screen with { Scene = GameScene.Hall };
        board = decline is null && screen.Is(GameScene.BountyBoard)
            ? reader.ReadPreparedBountyBoard(stamp, rgba, rank, reverse: true, rgba: true) : null;
        battle = decline is null && screen.Scene is GameScene.Unknown or GameScene.Battle
            ? battleReader.Read(stamp, rgba) : new(stamp, BountyTerrain.Unconfirmed, null);
        if (battle.Active)
            screen = screen with { Scene = GameScene.Battle };
        if (screen.Scene is GameScene.Home or GameScene.Hall or GameScene.BountyBoard or GameScene.Settlement)
            battleReader.Reset();
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        long now = Qpc.Now;
        if (sceneSince == 0)
            sceneSince = now;
        if (decline is { } reject)
        {
            combat.Update(new(stamp, BountyTerrain.Unconfirmed, null), touch);
            if (now >= lastAction)
                Tap(reject);
            return;
        }
        if (screen.Scene != previous)
        {
            GameScene exited = previous;
            if (exited == GameScene.BountyBoard && !boardJoin.JoinPressed) joined = false;
            previous = screen.Scene;
            rewardRequest = null;
            nextRewardRead = 0;
            if (screen.Scene != GameScene.Unknown)
                sceneSince = now;
            if (screen.Is(GameScene.BountyBoard) && exited is GameScene.Settlement or GameScene.Battle or GameScene.TeamRoom)
            {
                boardJoin.Reset();
                joined = fought = false;
            }
            if (screen.Scene is GameScene.BountyBoard or GameScene.ReverseBountyMenu)
            {
                if (settlementAt != 0)
                    onSettlement();
                settlementAt = 0;
            }
            touch.ChangeScene(stamp);
            return;
        }
        if (returning)
        {
            if (screen.Is(GameScene.Home))
                Parked = true;
            else if (now >= lastAction && screen.Scene is GameScene.Hall or GameScene.ReverseBountyMenu or GameScene.BountyBoard)
                Tap(new(65, 50), 1000);
            if (!Parked && now - sceneSince >= Qpc.Milliseconds(30_000))
                throw new InvalidOperationException("逆袭悬赏未能返回主页让出任务。");
            return;
        }
        if (settlementAt != 0 && now - settlementAt >= Qpc.Milliseconds(8000))
            throw new InvalidOperationException("未确认逆袭悬赏结算后已返回列表。");
        if (screen.Is(GameScene.Battle))
        {
            if (joined)
                fought = true;
            if (screen.Advice is { } advice)
            {
                combat.Update(new(stamp, BountyTerrain.Unconfirmed, null), touch);
                if (joined && advice.Point is { } action &&
                    screen.TapAt(action, touch, finger: 5, holdMs: 25))
                    reader.AcceptHayabusaAdvice(screen, advice);
                return;
            }
            if (joined)
                combat.Update(battle, touch, rewardQuotaExhausted: rewardLimitDay == DailyProgress.GameDay(DateTimeOffset.UtcNow),
                    skillHud: rgba);
            return;
        }
        if (joined && screen.Is(GameScene.TeamRoom))
        {
            if (screen.Ready is not null && now >= lastAction && reader.BountyMatches("room-grade-S") &&
                now - sceneSince < Qpc.Milliseconds(60_000) && Tap(screen.Ready, 800)) return;
            ReadRoomRewardLimit(stamp);
        }
        if (now < lastAction)
            return;
        if (board is { } teams)
        {
            if (!teams.ShowsOnlyS(reverse: true))
            {
                if (teams.SelectOnlyS(touch, reverse: true))
                    lastAction = now + Qpc.Milliseconds(700);
                else if (now - sceneSince >= Qpc.Milliseconds(15_000))
                    throw new InvalidOperationException("未确认逆袭悬赏等级筛选。");
                return;
            }
            var action = boardJoin.Update(screen, touch, now, teams.JoinS, teams.Refresh, teams.Feedback);
            if (action == BoardAction.Join)
            {
                joinedAt = now;
                joined = true;
            }
            else if (!boardJoin.Joining) joined = false;
            return;
        }
        switch (screen.Scene)
        {
            case GameScene.Home:
                boardJoin.Reset();
                joined = fought = false;
                hallSwipes = 0;
                Tap(screen.Find(GameControl.OpenGatheringHall), 3000);
                break;
            case GameScene.Hall:
                if (Tap(reader.FindHallBounty() ?? reader.OpenHallBounty(), 1400))
                    break;
                if (hallSwipes >= 6)
                    throw new InvalidOperationException("集会所未找到悬赏入口。");
                if (screen.BrowseHall(touch, moveLeft: hallSwipes < 3))
                {
                    hallSwipes++;
                    lastAction = now + Qpc.Milliseconds(1100);
                }
                break;
            case GameScene.ReverseBountyMenu:
                hallSwipes = 0;
                Tap(reverseEntry, 1500);
                break;
            case GameScene.TeamRoom:
                if (!joined)
                    throw new InvalidOperationException("未确认当前房间来自本轮逆袭 S 队伍。");
                if (now - sceneSince >= Qpc.Milliseconds(60_000))
                    throw new InvalidOperationException("队伍未在一分钟内开战。");
                Tap(screen.Ready, 1500);
                break;
            case GameScene.Settlement:
                if (!(joined && fought) && !reader.IsReverseSettlement())
                    throw new InvalidOperationException("未确认当前画面属于逆袭悬赏结算。");
                if (settlementAt == 0 && Tap(screen.ConfirmResult))
                    settlementAt = now;
                break;
            case GameScene.Unknown:
                int wait = joined ? 90_000 : 30_000;
                if (now - sceneSince >= Qpc.Milliseconds(wait))
                    throw new InvalidOperationException("未能识别逆袭悬赏的下一画面。");
                break;
        }

        bool Tap(ScreenPoint? point, int wait = 700)
        {
            if (point is not { } p || !screen.TapAt(p, touch, holdMs: 70))
                return false;
            lastAction = now + Qpc.Milliseconds(wait);
            return true;
        }
    }

    private void ReadRoomRewardLimit(FrameStamp frame)
    {
        DateOnly day = DailyProgress.GameDay(DateTimeOffset.UtcNow);
        if (rewardLimitDay == day || frame.CapturedAt < nextRewardRead || !reader.BountyMatches("room-grade-S")) return;
        using var area = new Mat(rgba, BountyRewardQuotas.RoomRewardArea);
        Cv2.CvtColor(area, roomReward, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, item => item.Frame == rewardRequest);
        if (result is not null)
        {
            if (result.Error is null && RoomShowsRewardLimit(result.Words, rewardEvidence, roomReward)) rewardLimitDay = day;
            rewardRequest = null;
            nextRewardRead = frame.CapturedAt + Qpc.Milliseconds(1000);
            return;
        }
        if (rewardRequest is { } sent && sent.Generation == frame.Generation &&
            !ocr.RequestExpired(sent, frame.CapturedAt, 1100)) return;
        roomReward.CopyTo(rewardEvidence);
        ocr.Submit(frame, "reverse-room-reward", roomReward);
        rewardRequest = frame;
    }

    internal static bool RoomShowsRewardLimit(OcrQueue.Word[] words, Mat evidence, Mat current) =>
        OcrLabels.Find(words, BountyRewardQuotas.RoomLimit, new(0, 0, evidence.Width, evidence.Height))
            .Any(hit => OcrLabels.SameGlyphs(evidence, current, hit.Bounds));

    public void Dispose()
    {
        roomReward.Dispose();
        rewardEvidence.Dispose();
        rgba.Dispose();
        battleReader.Dispose();
        combat.Dispose();
        reader.Dispose();
        vision.Dispose();
        rank.Dispose();
    }
}
