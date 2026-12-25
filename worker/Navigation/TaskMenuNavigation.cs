using OpenCvSharp;

namespace Ninja3Worker;

internal enum TaskMenuDestination { Home, Intelligence, Xumi, Abyss, FamilyAbyss, LandladyQuiz, BattlePass, RegionalBoss, WeekendActivity, CreativeWorkshop, FamilyBoss, FamilyWar, Mailbox, WarmSnowSolo, House }
internal readonly record struct BountyInvitation(char Grade, BountySocialGoal Source);

internal sealed class TaskMenuNavigation(string assets, OcrQueue? ocr = null, Func<BountyInvitation, bool>? accepts = null,
    Action<string>? invitationStatus = null, BountySquadMemory? squadMemory = null,
    Func<bool>? bountySquadReady = null) : IDisposable
{
    internal static readonly Rect InvitationText = new(75, 170, 775, 115);
    private static readonly Rect InvitationTitle = new(450, 185, 380, 52);
    private static readonly Rect AbyssInviteTitle = new(430, 170, 415, 70);
    private readonly GameScreenReader reader = new(assets, navigation: true, monthly: true, freeAttempts: true,
        limited: true, friends: true, petPatrol: true, village: true, shops: true, arena: true,
        bountyBoard: true, reverseBounty: true, dailyBounty: true, intelligence: true, familyBossRoom: true, workshop: true, weekendOni: true,
        rewardSplash: true, abyssResult: File.Exists(Path.Combine(assets, "abyss/result-continue.png")));
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly XumiVision xumi = new(assets);
    private readonly Mat menuTitle = new();
    private readonly Mat titleEvidence = new();
    private const string MenuArrow = "daily-cleanup/nav-quiz-back";
    private readonly bool hasMenuArrow = File.Exists(Path.Combine(assets, MenuArrow + ".png"));
    private (Rect Glyphs, GameScene Scene, ScreenPoint Back)? knownTitle;
    private FrameStamp? titleRequest;
    private GameScreen screen;
    private ScreenPoint? back;
    private ScreenPoint? reject;
    private FrameStamp? invitation;
    private bool chatPanel;
    private bool treasureInventory;
    private bool familyAbyss;
    private Rect? familyAbyssTitle;
    private long inviteSince;
    private bool reportedInvite;
    private (BountyInvitation Invite, Task<bool> Pressed, long At)? accepting;
    private GameScene previous;
    private long nextTap;
    private long returnAfter, observeUntil;
    private ScreenPoint? returnButton;
    private int returnAttempts;
    private bool verifyAgain, returnPressed, recovering;
    private Task<bool>? returnPress;
    private const string Arrived = "已确认到达";
    private string returnOutcome = "未尝试返回";
    private readonly BountySquadMemory rememberedSquad = squadMemory ?? new();
    private BountySquadSelection? squadSelection;
    internal MaintenanceNotice? Maintenance { get; } = ocr is null ? null : new(ocr);
    public BountyInvitation? AcceptedInvite { get; private set; }
    public bool HasIncomingInvitation => reject.HasValue || accepting is not null;
    public bool AwaitingKnownPage => back is null && screen.Scene is GameScene.Unknown or GameScene.Battle;
    internal bool ObservingReturn => Qpc.Now < observeUntil;
    public string EntryDiagnostic => $"页面={screen.Scene}，可验证退出={(back.HasValue ? "有" : "无")}，邀请={(HasIncomingInvitation ? "有" : "无")}";
    public string ReturnDiagnostic => returnOutcome;
    public bool HasEnteredGame => chatPanel || treasureInventory || reject.HasValue || screen.Scene is not (GameScene.Unknown or GameScene.Login or GameScene.NetworkError);
    public bool AtTaskMenu => treasureInventory || screen.Is(GameScene.Home) || back.HasValue &&
        screen.Scene is not (GameScene.Unknown or GameScene.Battle or GameScene.Login or GameScene.NetworkError);

    public bool NeedsSquad(int squad) => squad != 0 && rememberedSquad.Squad != squad;

    public void PrepareSquad(FrameStamp frame, TouchLoop touch, int squad, string activity, Action<string>? status)
    {
        if (screen.Frame != frame || reject.HasValue) return;
        if (squadSelection is null)
        {
            if (!screen.Is(GameScene.Home) || ocr is null) return;
            squadSelection = new(squad, ocr, status, rememberedSquad, activity, fromHome: true);
            squadSelection.Begin();
            status?.Invoke($"正在主页确认{activity}小队 {squad}。");
        }
        squadSelection.Observe(frame, rgba);
        squadSelection.Update(screen, touch);
        if (!squadSelection.Active) CancelSquadPreparation();
    }

    public bool PreparingSquad => squadSelection is not null;

    public void CancelSquadPreparation()
    {
        squadSelection?.Dispose();
        squadSelection = null;
    }

    public void RecognizeIdleInvitation(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        if (accepting is not null || PresetConfirmation.TeamInviteButtonsVisible(pixels))
            Recognize(frame, pixels);
        else
        {
            reject = null;
            ResetInvitation();
        }
    }

    public bool RecognizeActiveInvitation(FrameStamp frame, ReadOnlySpan<byte> pixels, bool familyAbyss = false,
        bool confirmedButtons = false)
    {
        if (accepts is null) return false;
        this.familyAbyss = familyAbyss;
        reject = null;
        if (confirmedButtons || PresetConfirmation.TeamInviteButtonsVisible(pixels))
        {
            GameScreenReader.CopyUpright(pixels, rgba);
            reject = reader.DeclineTeamInvitation(rgba);
        }
        if (reject is null && accepting is null)
        {
            ResetInvitation();
            return false;
        }
        if (familyAbyss && reject is not null && familyAbyssTitle is { } title)
        {
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            if (OcrLabels.SameGlyphs(evidence, bgra, title, 6)) return false;
            ResetInvitation();
        }
        screen = new(frame, GameScene.TeamInvitation);
        return true;
    }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        familyAbyss = false;
        back = null;
        chatPanel = false;
        treasureInventory = false;
        bool hall = reader.ReadHall(rgba);
        reject = reader.DeclineTeamInvitation();
        if (reject is not null)
        {
            screen = new(frame, GameScene.TeamInvitation);
            return;
        }
        if (squadSelection is not null)
        {
            screen = new(frame, !BountySquadSelection.ActiveOverlay(rgba) &&
                (reader.IsLoginHome(allowDailyVariant: true) || reader.Match("startup-home") is not null)
                ? GameScene.Home : GameScene.Unknown);
            return;
        }
        chatPanel = RegionalBossChat.Visible(rgba, rgba: true);
        if (chatPanel)
        {
            reject = null;
            screen = new(frame, GameScene.Unknown, Back: new(1210, 450));
            back = screen.Back;
            return;
        }
        if (WeekendVision.ReadRaceRecoveryExit(rgba) is { } raceExit)
        {
            screen = new(frame, GameScene.Settlement, Back: raceExit);
            back = raceExit;
            return;
        }
        if (reader.ReadBrawlRecoveryExit(rgba) is { } brawlExit)
        {
            screen = new(frame, GameScene.WeekendBrawlRecovery, Back: brawlExit);
            back = brawlExit;
            return;
        }
        if (ReadRaceMenuBack(rgba) is { } raceBack)
        {
            screen = new(frame, GameScene.WeekendRaceLobby, Back: raceBack);
            back = raceBack;
            return;
        }
        // Matching keeps the lobby header. Require the idle start button and the back arrow.
        if (WeekendVision.HasOldRaceLobby(rgba) &&
            WeekendVision.Share(rgba, new(51, 43, 30, 6), static p => WeekendVision.Minimum(p) > 210) > .85 &&
            WeekendVision.Share(rgba, new(44, 26, 45, 40), static p => WeekendVision.Minimum(p) > 210) is > .2 and < .4)
        {
            screen = new(frame, GameScene.WeekendRaceLobby, Back: new(65, 45));
            back = screen.Back;
            return;
        }
        if (reader.ReadFamilyBossPage(frame) is { } boss)
        {
            screen = boss;
            back = boss.Back;
            return;
        }
        if ((reader.ReadRewardSplash(frame, rgba) ?? reader.ReadIntelligenceScore(frame) ?? reader.ReadDrawReward(frame)) is { } result)
        {
            screen = result;
            back = result.ConfirmResult;
            return;
        }
        if (WorkshopCourse.SettlementBack(rgba) is { } workshopBack)
        {
            screen = new(frame, GameScene.Settlement, Back: workshopBack);
            back = workshopBack;
            return;
        }
        if (AbyssVision.ResultLayout(rgba) && reader.MatchOptional("abyss/result-continue") is { } continueAt)
        {
            screen = new(frame, GameScene.Settlement, Back: continueAt);
            back = continueAt;
            return;
        }
        if (reader.ArenaSettlement(rgba) is { } settlement)
        {
            screen = new(frame, GameScene.Settlement, Back: settlement);
            back = settlement;
            return;
        }
        if ((ArenaGale.MenuBack(rgba) ?? ArenaRewards.TournamentBack(reader, rgba)) is { } arenaBack)
        {
            screen = new(frame, GameScene.DuelArena, Back: arenaBack);
            back = arenaBack;
            return;
        }
        if (MailboxRewards.Visible(rgba))
        {
            screen = new(frame, GameScene.Mailbox, Back: MailboxRewards.Close);
            back = screen.Back;
            return;
        }
        if (hasMenuArrow && TreasureInventoryVisible(rgba) && reader.Match(MenuArrow) is { } inventoryBack)
        {
            treasureInventory = true;
            screen = new(frame, GameScene.Unknown, Back: inventoryBack);
            back = inventoryBack;
            return;
        }
        var pass = BattlePassPage.Read(rgba);
        if (pass.Section != BattlePassSection.None)
        {
            back = pass.Section switch
            {
                BattlePassSection.Introduction or BattlePassSection.UpgradeOffer or BattlePassSection.SprintNotice =>
                    BattlePassPage.DismissPromotion,
                BattlePassSection.LevelReward => BattlePassPage.ConfirmLevelReward,
                _ => BattlePassPage.Close
            };
            screen = new(frame, GameScene.BattlePass, Back: back);
            return;
        }
        if (BountySquadSelection.RecoveryPoint(rgba) is { } squadBack)
        {
            screen = new(frame, GameScene.SquadDeployment, Back: squadBack);
            back = squadBack;
            return;
        }
        if (VillageSweep.RewardTooltipVisible(reader, rgba))
        {
            screen = new(frame, GameScene.VillageRewardTooltip, Back: VillageSweep.DismissRewardTooltip);
            back = screen.Back;
            return;
        }
        // A full cross-activity search can outlive the input deadline. Once a daily menu
        // is identified, re-read its own overlays and controls on the next frame.
        if (screen.Scene is GameScene.Summon or GameScene.GoldVault or GameScene.SilverVault or
            GameScene.CurseRefinement or GameScene.Shop or GameScene.LimitedShop or GameScene.DailyShop or
            GameScene.BountyShop or GameScene.ShopPurchase or GameScene.VillageTrial)
        {
            var menu = reader.ReadPreparedUpright(frame, rgba);
            if (menu.Scene == screen.Scene && menu.Back is { } exit)
            {
                screen = menu;
                back = exit;
                return;
            }
        }
        // Use the same page evidence as the task itself, before the cross-activity scan/OCR.
        if (reader.ReadDailyMenuExit(frame) is { } dailyExit)
        {
            screen = dailyExit;
            back = dailyExit.Back;
            return;
        }
        if (reader.IsLoginHome(allowDailyVariant: true))
        {
            screen = new(frame, GameScene.Home);
            return;
        }
        var bounty = BountyReturnPage(frame);
        var family = bounty.HasValue ? null : reader.ReadFamilyPrayer(frame) ?? reader.ReadFamilyCourtyard(frame, rgba, rgba: true);
        screen = bounty ?? family ?? ActivityMenu(frame) ??
            (reader.IntelligenceTaskArea() is not null ? new(frame, GameScene.IntelligenceTasks, Back: new(1120, 111)) :
            reader.IsIntelligenceLobby() ? new(frame, GameScene.IntelligenceLobby, Back: new(50, 45)) :
            reader.LeavePracticeResult(rgba) is { } quit ? new(frame, GameScene.Settlement, Back: quit) :
            reader.IsTrainingMenu() ? new(frame, GameScene.TrainingSetup, Back: new(65, 50)) :
            reader.IsReverseBoard() ? new(frame, GameScene.BountyBoard) :
            hall ? new(frame, GameScene.Hall) :
            reader.DailyBountyScreen(reader.ReadPreparedUpright(frame, rgba)));
        back = screen.Scene switch
        {
            GameScene.Hall or GameScene.DailyBounty or GameScene.BountyOrders or GameScene.BountyMenu or
                GameScene.BountyBoard => new(65, 50),
            GameScene.Reward => screen.ConfirmResult ?? screen.Back,
            GameScene.Guide when family.HasValue => screen.Entry,
            _ => screen.Back
        };
    }

    private GameScreen? BountyReturnPage(FrameStamp frame)
    {
        if (reader.ReadBountyDefeat(frame) is { } defeat) return defeat;
        if (BountyRosterPage.Read(frame, rgba) is { } roster) return roster.Screen;
        if (reader.BountyMatches("leave-title") && reader.BountyMatches("leave-room-context"))
            return new(frame, GameScene.BountyLeaveRoom, Back: new(810, 525));
        if (reader.BountyMatches("room-footer"))
            return new(frame, GameScene.TeamRoom, Back: new(65, 50));
        if (reader.BountyMatches("tasks-title") && reader.BountyMatches("tasks-close"))
            return new(frame, GameScene.BountyTasks, Back: new(1025, 155));
        if (reader.BountyMatches("free-title"))
            return new(frame, GameScene.BountyFreeQuota, Back: new(810, 170));
        if (reader.BountyMatches("grade-title"))
            return new(frame, GameScene.BountyDifficulty, Back: new(895, 165));
        if (reader.BountyMatches("own-empty"))
            return new(frame, GameScene.BountyOwnedOrders, Back: new(1115, 670));
        if (reader.BountyMatches("reward-blank-title") && reader.BountyMatches("reward-blank-close"))
            return new(frame, GameScene.Reward, Back: new(640, 645));
        if (reader.ReadBountyVictory(frame, reader.Match("result-confirm")) is { } victory) return victory;
        if (reader.BountyMatches("daily-title"))
            return new(frame, GameScene.DailyBounty);
        if (reader.BountyMatches("order-title") || reader.BountyMatches("order-locked-title"))
            return new(frame, GameScene.BountyOrders);
        if (reader.BountyMatches("hub-title"))
            return new(frame, GameScene.BountyMenu);
        if (reader.OpenReverseBounty() is not null)
            return new(frame, GameScene.ReverseBountyMenu, Back: new(65, 50));
        return null;
    }

    // The arrow is shared across many menus. Also require the treasure title,
    // the selected all-items filter, the grade tabs and both inventory actions.
    private static bool TreasureInventoryVisible(Mat rgba)
    {
        static bool Blue(Vec4b p) => p.Item0 < 130 && p.Item1 > 110 && p.Item2 > 180;
        static bool White(Vec4b p) => WeekendVision.Minimum(p) > 210;

        return BattlePassPage.IsGold(rgba.At<Vec4b>(146, 789)) &&
            WeekendVision.Share(rgba, new(124, 20, 128, 68), White, step: 2) is > .18 and < .27 &&
            WeekendVision.Share(rgba, new(260, 18, 56, 54), White, step: 2) is > .25 and < .38 &&
            WeekendVision.Share(rgba, new(782, 135, 489, 44), Blue, step: 2) > .55 &&
            WeekendVision.Share(rgba, new(824, 640, 181, 48), Blue, step: 2) > .70 &&
            WeekendVision.Share(rgba, new(1054, 640, 181, 48), Blue, step: 2) > .70;
    }

    internal static ScreenPoint? ReadRaceMenuBack(Mat rgba)
    {
        double White(Rect area) => WeekendVision.Share(rgba, area, static p => WeekendVision.Minimum(p) > 210, step: 2);
        double Black(Rect area) => WeekendVision.Share(rgba, area, static p => WeekendVision.Maximum(p) < 65, step: 2);
        double Ink(Rect area) => WeekendVision.Share(rgba, area, static p => WeekendVision.Maximum(p) < 105);

        // The tutorial dims the back arrow, shop label and race title and covers "前往活动".
        Rect title = new(352, 147, 348, 111);
        if (White(new(46, 54, 41, 7)) > .85 && White(new(31, 30, 64, 57)) is > .21 and < .38 &&
            White(new(1170, 76, 92, 24)) is > .17 and < .36 &&
            White(title) is > .29 and < .44 && Black(title) is > .25 and < .42 &&
            WeekendVision.Share(rgba, new(943, 607, 257, 55), BattlePassPage.IsGold, step: 2) > .75 &&
            Ink(new(1016, 621, 111, 28)) is > .22 and < .43)
            return new(62, 55);

        // Matching keeps the back arrow and both ranking tabs. Require an idle button too.
        if (White(new(39, 35, 28, 6)) < .85 || White(new(29, 16, 48, 42)) is < .23 or > .39 ||
            White(new(78, 90, 129, 26)) is < .21 or > .37 || White(new(473, 90, 103, 26)) is < .21 or > .37)
            return null;

        // The red play icon on the black "进入观战" button confirms the page, never a tap target.
        if (Black(new(948, 633, 181, 48)) > .72 && White(new(970, 642, 115, 28)) is > .20 and < .39 &&
            White(new(893, 647, 8, 18)) > .82 &&
            WeekendVision.Share(rgba, new(858, 633, 80, 46), static p =>
                p.Item0 > 180 && p.Item1 is > 50 and < 120 && p.Item2 < 95 && p.Item0 > p.Item1 + 90, step: 2) > .74)
            return new(53, 38);

        if (Black(new(880, 639, 205, 6)) < .4 || Black(new(880, 704, 205, 5)) < .45 ||
            WeekendVision.Share(rgba, new(864, 645, 250, 56), static p =>
                p.Item2 > 145 && p.Item2 > p.Item0 + 60 && p.Item1 > p.Item0 + 44, step: 2) < .72 ||
            Ink(new(931, 659, 120, 31)) is < .14 or > .36)
            return null;

        // The moving glint can hide one end of "开始比赛", never both.
        bool first = Ink(new(934, 673, 23, 3)) > .76 && Ink(new(940, 667, 3, 15)) > .6;
        bool last = Ink(new(1025, 662, 22, 2)) > .8 && Ink(new(1031, 677, 11, 2)) > .8;
        return first || last ? new(53, 38) : null;
    }

    private GameScreen? ActivityMenu(FrameStamp frame)
    {
        var page = xumi.ReadPrepared(frame, rgba, hall: false, reader.PreparedMatcher);
        GameScene xumiScene = page.Phase switch
        {
            XumiPhase.Tasks => GameScene.XumiTasks, XumiPhase.Lobby => GameScene.XumiLobby,
            XumiPhase.Setup => GameScene.XumiSetup, _ => GameScene.Unknown
        };
        if (xumiScene != GameScene.Unknown) return new(frame, xumiScene, Back: page.Back);
        if (AbyssVision.ReadMenu(frame, rgba) is { } dungeon)
            return dungeon.Phase == AbyssPhase.Preparation
                ? new(frame, GameScene.AbyssPreparation, Back: dungeon.BackToAdventure)
                : new(frame, GameScene.AbyssRewards, Back: dungeon.CloseRewardPanel);
        if (reader.Match("daily-cleanup/duel-arena-menu") is not null)
            return new(frame, GameScene.DuelArena, Back: new(75, 55));
        if (reader.Match("daily-cleanup/friend-list") is not null)
            return new(frame, GameScene.Friends, Back: new(55, 46));
        var workshop = reader.ReadPreparedWorkshop();
        if (workshop != WorkshopPanel.None)
            return new(frame, GameScene.CreativeWorkshop, Back: workshop switch
            {
                WorkshopPanel.Tasks => new(1146, 78),
                WorkshopPanel.Details => new(660, 600),
                _ => new(57, 45)
            });
        if (reader.ReadOniLobby())
            return new(frame, GameScene.OniActivity, Back: new(55, 52));
        if (reader.BrawlStart() is not null)
            return new(frame, GameScene.WeekendBrawl, Back: new(50, 45));
        if (reader.IsBrawlIntroPage())
            return new(frame, GameScene.WeekendBrawl, Back: new(65, 55));
        bool workshopDetail = WeekendVision.Share(rgba, new(711, 7, 28, 47),
                static p => p.Item2 > p.Item1 + 55 && p.Item1 > p.Item0 + 30, step: 2) > .85 &&
            WeekendVision.Share(rgba, new(1154, 653, 40, 21), BattlePassPage.IsGold, step: 2) > .75;
        bool squadPrompt = BountySquadSelection.MightBeEquipPrompt(rgba);
        if (ocr is null || !squadPrompt && !workshopDetail && (
            WeekendVision.Share(rgba, new(44, 39, 34, 24), static p => WeekendVision.Minimum(p) > 200) < .4 ||
            WeekendVision.Share(rgba, new(27, 20, 81, 65), static p => WeekendVision.Maximum(p) < 80) < .35))
        {
            knownTitle = null;
            titleRequest = null;
            return null;
        }
        using var crop = new Mat(rgba, new Rect(0, 0, FrameLoop.Width, workshopDetail ? FrameLoop.Height : squadPrompt ? 575 : 120));
        Cv2.CvtColor(crop, menuTitle, ColorConversionCodes.RGBA2BGRA);
        if (!squadPrompt && knownTitle is { } known && OcrLabels.SameGlyphs(titleEvidence, menuTitle, known.Glyphs, 5))
            return new(frame, known.Scene, Back: known.Back);
        knownTitle = null;
        var result = ocr.TakeConfirmed(frame, candidate => candidate.Frame == titleRequest && candidate.Region == "navigation-menu-title");
        if (result is not null)
        {
            titleRequest = null;
            if (result.Error is { } error) throw new InvalidOperationException("任务导航标题识别失败。", error);
            if (squadPrompt)
            {
                if (OcrLabels.FindStable(result.Words, titleEvidence, menuTitle,
                        BountySquadSelection.EquipQuestionPattern, BountySquadSelection.EquipQuestion) is not null &&
                    OcrLabels.FindStable(result.Words, titleEvidence, menuTitle,
                        "^取消$", BountySquadSelection.EquipCancelLabel) is not null)
                    return new(frame, GameScene.SquadDeployment, Back: new(470, 530));
                return null;
            }
            Rect title = new(100, 10, 280, 85);
            if (workshopDetail && OcrLabels.FindStable(result.Words, titleEvidence, menuTitle,
                    "地图通关率", new(1025, 408, 226, 62)) is not null &&
                OcrLabels.FindStable(result.Words, titleEvidence, menuTitle,
                    "单人挑战", new(1070, 645, 198, 74)) is not null)
                return Page("创意工坊", title, GameScene.CreativeWorkshop, new(660, 600));
            return Page("深[渊淵]挑战", title, GameScene.FamilyAbyssChallenge, new(47, 45)) ??
                Page("创意工坊", title, GameScene.CreativeWorkshop, new(57, 45)) ??
                (OcrLabels.Find(result.Words, "活动商店", new(1150, 62, 130, 54)).Any()
                    ? Page("讨[伐代]鬼族", new(82, 4, 361, 103), GameScene.OniActivity, new(55, 52)) : null) ??

                Page("武道大会", new(90, 0, 510, 95), GameScene.DuelArena, new(53, 46)) ??
                Page(ArenaRewards.Landlady, new(990, 58, 175, 58), GameScene.DuelArena, new(60, 50));

            GameScreen? Page(string label, Rect area, GameScene scene, ScreenPoint button)
            {
                foreach (var hit in OcrLabels.Find(result.Words, label, area))
                {
                    if (!OcrLabels.SameGlyphs(titleEvidence, menuTitle, hit.Bounds, 5)) continue;
                    knownTitle = (hit.Bounds, scene, button);
                    return new(frame, scene, Back: button);
                }
                return null;
            }
        }
        if (titleRequest is not { } sent || sent.Generation != frame.Generation ||
            ocr.RequestExpired(sent, frame.CapturedAt, 1000))
        {
            menuTitle.CopyTo(titleEvidence);
            ocr.Submit(frame, "navigation-menu-title", menuTitle);
            titleRequest = frame;
        }
        return null;
    }

    internal void ResetReturn()
    {
        previous = GameScene.Unknown;
        returnButton = null;
        returnPress = null;
        observeUntil = returnAfter = returnAttempts = 0;
        verifyAgain = returnPressed = recovering = false;
        returnOutcome = "未尝试返回";
    }

    internal bool RefreshUnknownPage()
    {
        if (recovering || screen.Scene != GameScene.Unknown || back.HasValue || HasIncomingInvitation) return false;
        knownTitle = null;
        titleRequest = null;
        verifyAgain = recovering = true;
        return true;
    }

    // A positive press on a confirmation or result must never trigger a second
    // click. Only stable menu exits can be retried after re-reading the button.
    internal static bool CanRetryReturn(GameScene scene) => scene is
        GameScene.Hall or GameScene.RankTasks or GameScene.Friends or GameScene.RiceInbox or GameScene.Mailbox or
        GameScene.PetPatrol or GameScene.TrainingSetup or GameScene.LandladyQuiz or GameScene.IntelligenceTasks or
        GameScene.IntelligenceLobby or GameScene.BountyMenu or GameScene.BountyOrders or GameScene.DailyBounty or
        GameScene.AbyssAdventure or GameScene.FamilyHall or GameScene.WeekendRaceLobby;

    public bool ReturnToHome(FrameStamp frame, TouchLoop touch, TaskMenuDestination destination = TaskMenuDestination.Home,
        Action<string>? status = null)
    {
        AcceptedInvite = null;
        if (screen.Frame != frame)
            return true;
        if (returnOutcome == Arrived) returnOutcome = "未尝试返回";
        long now = Qpc.Now;
        if (destination == TaskMenuDestination.FamilyAbyss && reject.HasValue) return false;
        if (HandleIncoming(frame, touch))
        {
            verifyAgain = true;
            return AcceptedInvite is null;
        }
        if (treasureInventory && destination != TaskMenuDestination.Home)
        {
            verifyAgain = true;
            return true;
        }
        // A menu may fade out before its parent is visible. During the existing
        // return delay this frame cannot prove that the next activity owns it.
        if (!chatPanel && screen.Is(GameScene.Unknown) && frame.CapturedAt < returnAfter)
            return true;
        if (screen.Is(GameScene.Unknown) && back is null && titleRequest is { } reading &&
            reading.Generation == frame.Generation)
            // Waiting for the second OCR result must not restart the scene
            // generation. Its evidence is checked against the current frame.
            return true;
        bool atDestination = chatPanel ? destination == TaskMenuDestination.RegionalBoss :
            screen.Is(GameScene.Home) || destination switch
        {
            TaskMenuDestination.Intelligence => screen.Scene is GameScene.IntelligenceTasks or GameScene.IntelligenceLobby,
            TaskMenuDestination.Xumi => screen.Scene is GameScene.XumiTasks or GameScene.XumiLobby or GameScene.XumiSetup,
            TaskMenuDestination.Abyss => screen.Scene is GameScene.AbyssAdventure or GameScene.AbyssPreparation or GameScene.AbyssRewards or GameScene.FamilyHall,
            TaskMenuDestination.FamilyAbyss => screen.Scene is GameScene.AbyssAdventure or GameScene.FamilyAbyssChallenge or
                GameScene.FamilyHall or GameScene.Unknown or GameScene.Battle,
            TaskMenuDestination.FamilyBoss => screen.Scene is GameScene.FamilyHall or GameScene.FamilyBossBoard or GameScene.Unknown,
            TaskMenuDestination.FamilyWar => screen.Scene is GameScene.FamilyHall or GameScene.Unknown,
            TaskMenuDestination.WarmSnowSolo => screen.Is(GameScene.Unknown) && back is null &&
                squadSelection is null && reader.IsWarmSnowGear(),
            TaskMenuDestination.Mailbox => screen.Is(GameScene.Mailbox),
            TaskMenuDestination.House => screen.Scene is GameScene.House or GameScene.HouseRiceShortage or GameScene.HousePicker,
            TaskMenuDestination.WeekendActivity => screen.Scene is GameScene.Hall or GameScene.WeekendBrawl or GameScene.Unknown,
            TaskMenuDestination.CreativeWorkshop => screen.Scene is GameScene.Hall or GameScene.CreativeWorkshop or GameScene.Unknown,
            TaskMenuDestination.LandladyQuiz => screen.Is(GameScene.LandladyQuiz),
            TaskMenuDestination.BattlePass => screen.Is(GameScene.BattlePass),
            _ => false
        };
        if (atDestination)
        {
            if (recovering && screen.Scene is not (GameScene.Unknown or GameScene.Battle))
                status?.Invoke($"恢复成功 · 任务导航 · 已确认到达 {screen.Scene}。");
            nextTap = 0;
            ResetReturn();
            returnOutcome = Arrived;
            return false;
        }
        if (returnPress is { IsCompleted: true } completed)
        {
            returnPressed = completed.IsCompletedSuccessfully && completed.Result;
            if (!returnPressed) observeUntil = 0;
            returnOutcome = returnPressed ? "返回已按下，尚未确认离开" : "返回未执行";
            returnPress = null;
        }
        if (back is not { } button || screen.Scene is GameScene.Battle or GameScene.NetworkError or GameScene.Login ||
            screen.Scene == GameScene.Unknown && !chatPanel && !treasureInventory)
        {
            verifyAgain = true;
            return true;
        }
        if (previous != screen.Scene || returnButton != button)
        {
            previous = screen.Scene;
            returnButton = button;
            returnPress = null;
            observeUntil = returnAfter = returnAttempts = 0;
            returnPressed = false;
            verifyAgain = true;
        }
        if (frame.CapturedAt < returnAfter || returnPress is not null || returnAttempts >= 3 ||
            returnPressed && !CanRetryReturn(screen.Scene))
            return true;
        if (verifyAgain)
        {
            returnOutcome = "已定位返回，等待新帧";
            if (touch.ChangeScene(frame))
            {
                verifyAgain = false;
                if (CanRetryReturn(screen.Scene)) observeUntil = now + Qpc.Milliseconds(250);
            }
            return true;
        }
        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (screen.TapAt(button, touch, holdMs: 65, pressed: receipt))
        {
            returnPress = receipt.Task;
            returnOutcome = "返回已排队";
            if (returnAttempts > 0)
            {
                recovering = true;
                status?.Invoke($"自动恢复 · 任务导航 · 已重新确认 {screen.Scene} 返回按钮，第 {returnAttempts}/2 次重试。");
            }
            returnAttempts++;
            verifyAgain = true;
            returnAfter = now + Qpc.Milliseconds(750 * returnAttempts);
            if (CanRetryReturn(screen.Scene)) observeUntil = now + Qpc.Milliseconds(750);
        }
        else
            returnOutcome = $"返回未入队，帧龄={(Qpc.Now - frame.CapturedAt) * 1000 / System.Diagnostics.Stopwatch.Frequency}ms";
        return true;
    }

    public bool HandleIncoming(FrameStamp frame, TouchLoop touch)
    {
        AcceptedInvite = null;
        if (screen.Frame != frame) return false;
        long now = Qpc.Now;
        if (accepting is { } waiting)
        {
            if (!waiting.Pressed.IsCompleted) return true;
            if (waiting.Pressed.IsCompletedSuccessfully && waiting.Pressed.Result)
            {
                if (reject is null)
                {
                    AcceptedInvite = waiting.Invite;
                    ResetInvitation();
                    return true;
                }
                if (now - waiting.At < Qpc.Milliseconds(1500)) return true;
            }
            accepting = null;
        }
        if (reject is not { } decline) { ResetInvitation(); return false; }
        if (inviteSince == 0)
        {
            inviteSince = now;
            nextTap = 0;
            touch.ChangeScene(frame);
            return true;
        }
        if (now < nextTap) return true;
        if (ocr is null || accepts is null) { Tap(decline); return true; }
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, item => item.Frame == invitation);
        if (result is not null)
        {
            invitation = null;
            if (result.Error is null && ReadInvitation(result.Words, evidence, bgra, reader.IsFriendInvitation()) is { } invite)
            {
                string source = invite.Source == BountySocialGoal.Friend ? "好友" : "族员";
                if (!accepts(invite))
                {
                    if (Tap(decline)) Report($"按悬赏配置拒绝{source}的{invite.Grade}级邀请。");
                }
                else if (bountySquadReady?.Invoke() == false)
                {
                    if (Tap(decline)) Report($"尚未在主页确认悬赏小队，拒绝{source}的{invite.Grade}级邀请。");
                }
                else if (reader.AcceptTeamInvitation() is { } accept)
                {
                    var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (screen.TapAt(accept, touch, holdMs: 70, pressed: receipt))
                        accepting = (invite, receipt.Task, now);
                }
            }
            else if (result.Error is null && IsUnsupportedBountyInvitation(result.Words, evidence, bgra))
            {
                if (Tap(decline)) Report("已拒绝超出支持等级（最高 S）的悬赏邀请。");
            }
            else if (familyAbyss && result.Error is null && OcrLabels.Find(result.Words,
                "^家族深[渊淵]组队邀请$", AbyssInviteTitle).FirstOrDefault(hit =>
                    OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 6)) is { Bounds.Width: > 0 } abyss)
            {
                familyAbyssTitle = abyss.Bounds;
            }
            else if (result.Error is null && OcrLabels.Find(result.Words,
                "^(?:家族(?:首领|BOSS|深[渊淵])(?:组队邀请)?|多人竞速|同屏竞速|讨伐鬼族|情报模拟战|悬赏反打)$",
                InvitationTitle).Any(hit => OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 6)))
            {
                if (Tap(decline)) Report("已识别为非所选悬赏邀请，按配置拒绝。");
            }
            else if (!familyAbyss && now - inviteSince >= Qpc.Milliseconds(3200) &&
                reader.AcceptTeamInvitation() is not null && OcrLabels.SameGlyphs(evidence, bgra, InvitationTitle, 6))
            {
                if (Tap(decline)) Report("未能确认队伍邀请的来源或等级，已拒绝并继续当前任务。");
            }
            return true;
        }
        if (invitation is not { } sent || ocr.RequestExpired(sent, now, 1200))
        {
            bgra.CopyTo(evidence);
            ocr.Submit(frame, "bounty-invitation", bgra, InvitationText);
            invitation = frame;
        }
        return true;

        bool Tap(ScreenPoint point)
        {
            if (!screen.TapAt(point, touch, holdMs: 70))
                return false;
            nextTap = now + Qpc.Milliseconds(750);
            return true;
        }

        void Report(string message)
        {
            if (reportedInvite) return;
            reportedInvite = true;
            invitationStatus?.Invoke(message);
        }
    }

    private void ResetInvitation()
    {
        accepting = null;
        inviteSince = 0;
        invitation = null;
        familyAbyssTitle = null;
        reportedInvite = false;
    }

    internal static BountyInvitation? ReadInvitation(OcrQueue.Word[] words, Mat evidence, Mat current, bool friend)
    {
        bool Fresh(OcrLabels.Hit hit) => OcrLabels.SameGlyphs(evidence, current, hit.Bounds, 6);
        var source = friend ? BountySocialGoal.Friend : BountySocialGoal.None;
        foreach (var sender in OcrLabels.Find(words, "来自(?:好友|族[员員])", new(85, 195, 255, 50)).Where(Fresh))
            source |= sender.Text.EndsWith("好友", StringComparison.Ordinal) ? BountySocialGoal.Friend : BountySocialGoal.Family;
        if (source is not (BountySocialGoal.Friend or BountySocialGoal.Family)) return null;
        var titles = OcrLabels.Find(words, "^(?:[ABCD]级每日|S级召令)悬?赏$", InvitationTitle);
        return titles.Length == 1 && Fresh(titles[0]) ? new(titles[0].Text[0], source) : null;
    }

    internal static bool IsUnsupportedBountyInvitation(OcrQueue.Word[] words, Mat evidence, Mat current) =>
        OcrLabels.Find(words, @"^SS(?:\+|S)?级?(?:每日|召令)?悬?赏(?:令|组队邀请)?$", InvitationTitle)
            .Any(hit => OcrLabels.SameGlyphs(evidence, current, hit.Bounds, 6));

    public void Dispose()
    {
        CancelSquadPreparation();
        xumi.Dispose();
        menuTitle.Dispose();
        titleEvidence.Dispose();
        rgba.Dispose();
        bgra.Dispose();
        evidence.Dispose();
        reader.Dispose();
    }
}
