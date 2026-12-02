using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class ReverseBounty(string assets, RankModel rank, HayabusaPlayer player, HayabusaObjectModel attacks,
    int joinInterval, Action onSettlement, OcrQueue ocr, int bountySquad = 0, Action<string>? status = null,
    BountySquadMemory? squadMemory = null)
    : IReverseBounty
{
    public static IReverseBounty Create(string assets, RankModel rank, HayabusaPlayer player, HayabusaObjectModel attacks,
        int joinInterval, Action onSettlement, OcrQueue ocr, int bountySquad, Action<string>? status,
        BountySquadMemory? squadMemory) =>
        new ReverseBounty(assets, rank, player, attacks, joinInterval, onSettlement, ocr, bountySquad, status, squadMemory);

    private readonly GameScreenReader reader = new(assets, navigation: true, player: player,
        bountyBoard: true, reverseBounty: true, dailyBounty: true, attacks: attacks, bossOnly: true);
    private readonly BountyBattleReader battleReader = new(assets, readGroundCoins: true);
    private readonly BountyBattle combat = new();
    private readonly TaskMenuNavigation? squadNavigation = bountySquad == 0 ? null : new(assets, ocr, squadMemory: squadMemory);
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
    private long lastRefresh;
    private long sceneSince;
    private long joinedAt;
    private long settlementAt;
    private long squadPreparationSince;
    private int hallSwipes;
    private ScreenPoint? joinPoint;
    private bool training;
    private bool joined;
    private bool attempted;
    private bool fought;

    public bool KeepPreparedSquad => !training && squadNavigation?.NeedsSquad(bountySquad) == false;

    public CaptureContext CaptureMode => screen.Scene switch
    {
        GameScene.BountyBoard => CaptureContext.Responsive,
        GameScene.Battle => CaptureContext.Combat,
        _ => CaptureContext.Work
    };

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        screen = reader.ReadMuMu(stamp, pixels, rgba);
        if (NeedsSquad()) squadNavigation!.Recognize(stamp, pixels);
        decline = reader.DeclineTeamInvitation();
        reverseEntry = decline is null && screen.Is(GameScene.Unknown) ? reader.OpenReverseBounty() : null;
        if (reverseEntry is not null)
            screen = screen with { Scene = GameScene.ReverseBountyMenu };
        else if (screen.Is(GameScene.Unknown) && reader.IsHall())
            screen = screen with { Scene = GameScene.Hall };
        board = decline is null && screen.Is(GameScene.BountyBoard)
            ? reader.ReadBountyBoard(stamp, rgba, rank, reverse: true, rgba: true) : null;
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
        if (NeedsSquad() && squadNavigation is { } navigation)
        {
            if (squadPreparationSince == 0) squadPreparationSince = now;
            if (now - squadPreparationSince > Qpc.Milliseconds(90_000))
                throw new InvalidOperationException("逆袭悬赏未能返回主页确认小队。");
            if (navigation.PreparingSquad || !navigation.ReturnToHome(stamp, touch))
                navigation.PrepareSquad(stamp, touch, bountySquad, "逆袭悬赏", status);
            return;
        }
        squadPreparationSince = 0;
        if (screen.Scene != previous)
        {
            GameScene exited = previous;
            previous = screen.Scene;
            rewardRequest = null;
            nextRewardRead = 0;
            if (screen.Scene != GameScene.Unknown)
                sceneSince = now;
            if (screen.Is(GameScene.BountyBoard) && exited is GameScene.Settlement or GameScene.Battle or GameScene.TeamRoom)
            {
                joined = fought = attempted = false;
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
        if (settlementAt != 0 && now - settlementAt >= Qpc.Milliseconds(8000))
            throw new InvalidOperationException("未确认逆袭悬赏结算后已返回列表。");
        if (screen.Is(GameScene.TrainingSetup))
        {
            training = true;
            joined = fought = attempted = false;
            return;
        }
        if (screen.Is(GameScene.Battle))
        {
            if (joined)
                fought = true;
            if (screen.Advice is { } advice)
            {
                combat.Update(new(stamp, BountyTerrain.Unconfirmed, null), touch);
                if ((joined || training) && advice.Point is { } action &&
                    screen.TapAt(action, touch, finger: 5, holdMs: 25))
                    reader.AcceptHayabusaAdvice(screen, advice);
                return;
            }
            if (joined || training)
                combat.Update(battle, touch, rewardQuotaExhausted: joined && !training &&
                    rewardLimitDay == DailyProgress.GameDay(DateTimeOffset.UtcNow));
            return;
        }
        if (joined && screen.Is(GameScene.TeamRoom)) ReadRoomRewardLimit(stamp);
        if (now < lastAction)
            return;
        if (board is { } teams)
        {
            training = false;
            if (!teams.ShowsOnlyS(reverse: true))
            {
                if (teams.SelectOnlyS(touch, reverse: true))
                    lastAction = now + Qpc.Milliseconds(700);
                else if (now - sceneSince >= Qpc.Milliseconds(15_000))
                    throw new InvalidOperationException("未确认逆袭悬赏等级筛选。");
                return;
            }
            bool sameTeam = joined && teams.JoinS == joinPoint && now - joinedAt < Qpc.Milliseconds(5000);
            if ((!attempted || sameTeam) && teams.JoinSRoom(touch, reverse: true))
            {
                if (!joined)
                {
                    joinedAt = now;
                }
                attempted = joined = true;
                joinPoint = teams.JoinS;
                lastAction = now + Qpc.Milliseconds(joinInterval);
                return;
            }
            if (joined && teams.Feedback != JoinFeedback.Unavailable && now - joinedAt < Qpc.Milliseconds(5000))
                return;
            if (now - lastRefresh >= Qpc.Milliseconds(1000) && teams.RefreshTeams(touch))
            {
                lastRefresh = now;
                lastAction = now + Qpc.Milliseconds(180);
                attempted = joined = false;
            }
            return;
        }
        switch (screen.Scene)
        {
            case GameScene.Home:
                training = joined = attempted = fought = false;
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
                int wait = training ? 45_000 : joined ? 90_000 : 30_000;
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
        squadNavigation?.Dispose();
        battleReader.Dispose();
        reader.Dispose();
    }

    private bool NeedsSquad() => !joined && !training && screen.Scene != GameScene.TrainingSetup &&
        squadNavigation?.NeedsSquad(bountySquad) == true;
}
