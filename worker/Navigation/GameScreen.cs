using OpenCvSharp;

namespace Ninja3Worker;

internal enum GameScene
{
    Unknown,
    NetworkError,
    Login,
    Home,
    Hall,
    ReverseBountyMenu,
    BountyMenu,
    DailyBounty,
    BountyOrders,
    BountyTasks,
    BountyDifficulty,
    BountyFreeQuota,
    BountyOwnedOrders,
    BountyLeaveRoom,
    BountyDefeat,
    BountyBoard,
    TeamInvitation,
    TeamRoom,
    TrainingSetup,
    IntelligenceTasks,
    IntelligenceLobby,
    XumiTasks,
    XumiLobby,
    XumiSetup,
    AbyssAdventure,
    FamilyAbyssChallenge,
    AbyssPreparation,
    AbyssRewards,
    Battle,
    Settlement,
    MonthlySignIn,
    Reward,
    DefaultPreset,
    Summon,
    SilverVault,
    GoldVault,
    CurseRefinement,
    FamilyHall,
    FamilyBossBoard,
    FamilyPrayer,
    Guide,
    Anniversary,
    TenDaySignIn,
    TenDayRewardDetails,
    FestivalGift,
    House,
    HouseRiceShortage,
    HousePicker,
    HouseTrainingFee,
    Friends,
    RiceInbox,
    RankTasks,
    RankPreview,
    VillageTrial,
    PetPatrol,
    DuelArena,
    LandladyQuiz,
    Shop,
    LimitedShop,
    DailyShop,
    BountyShop,
    ShopPurchase,
    BattlePass,
    SquadDeployment,
    CreativeWorkshop, OniActivity, VillageRewardTooltip, Mailbox, ClientUpdate, WeekendBrawl, WeekendBrawlRecovery,
    WeekendRaceLobby
}

internal enum GameControl
{
    Jump,
    Slide,
    Refresh,
    Ready,
    ConfirmResult,
    OpenMonthlySignIn,
    Back,
    Entry,
    FreeAttempt,
    LimitedSignIn,
    ClaimTraining,
    OpenGatheringHall,
    OpenSquad,
    OpenFamilyHall,
    OpenMail,
    OpenDuelArena,
    OpenHouse,
    OpenNinjaRank,
    OpenFriends,
    OpenRiceInbox,
    OpenShop,
    OpenDailyShop,
    OpenBountyShop
}

internal readonly record struct ScreenPoint(int X, int Y);

internal readonly partial record struct GameScreen(FrameStamp Frame, GameScene Scene,
    ScreenPoint? Jump = null, ScreenPoint? Slide = null, ScreenPoint? Refresh = null,
    ScreenPoint? Ready = null, ScreenPoint? ConfirmResult = null, PlayerBody? Player = null,
    ScreenPoint? OpenMonthlySignIn = null, bool SignInSidebar = false,
    ScreenPoint? Back = null, ScreenPoint? Entry = null, ScreenPoint? FreeAttempt = null,
    ScreenPoint? LimitedSignIn = null, ScreenPoint? ClaimTraining = null,
    ScreenPoint? OpenFriends = null, HayabusaObject[]? Attacks = null, HayabusaAdvice? Advice = null,
    HayabusaBoard? Formation = null, ScreenPoint? BuyWithNinjaCoins = null,
    HayabusaDodgeControls? DodgeControls = null, int? RopeHeight = null, RopePosition? PlayerPosition = null,
    HayabusaFlashResponse? FlashResponse = null, double? PlayerVerticalVelocity = null)
{
    public bool Is(GameScene scene) => Scene == scene;
    public bool IsBountyInviteCheckpoint => Scene is GameScene.Home or GameScene.Hall or GameScene.BountyMenu or
        GameScene.DailyBounty or GameScene.BountyOrders;

    public bool BrowseHall(TouchLoop touch, bool moveLeft, int distance = 750)
    {
        ScreenPoint from = new(moveLeft ? 1050 : 300, 400);
        return Is(GameScene.Hall) && touch.Swipe(Frame, from, new(from.X + (moveLeft ? -distance : distance), 400),
            durationMs: 480);
    }

    public ScreenPoint? Find(GameControl control) => control switch
    {
        GameControl.Jump => Jump,
        GameControl.Slide => Slide,
        GameControl.Refresh => Refresh,
        GameControl.Ready => Ready,
        GameControl.ConfirmResult => ConfirmResult,
        GameControl.OpenMonthlySignIn => OpenMonthlySignIn,
        GameControl.Back => Back,
        GameControl.Entry => Entry,
        GameControl.FreeAttempt => FreeAttempt,
        GameControl.LimitedSignIn => LimitedSignIn,
        GameControl.ClaimTraining => ClaimTraining,
        _ => FindNavigation(control)
    };

    public bool Tap(GameControl control, TouchLoop touch, int holdMs = 20)
    {
        if (Find(control) is not { } point)
            return false;
        return TapAt(point, touch, control == GameControl.Slide ? 1 : 3, holdMs);
    }

    public bool TapAt(ScreenPoint point, TouchLoop touch, int finger = 3, int holdMs = 20,
        TaskCompletionSource<bool>? pressed = null, TouchDownTiming? timing = null)
    {
        if (holdMs is <= 0 or >= 180)
            throw new ArgumentOutOfRangeException(nameof(holdMs));
        long now = Qpc.Now;
        long expires = Frame.CapturedAt + Qpc.Milliseconds(200);
        long hold = Qpc.Milliseconds(holdMs);
        long deadline = Math.Min(expires - hold, now + Qpc.Milliseconds(15));
        if (deadline < now)
            return false;
        return touch.Submit(new(Frame, now, expires, finger, false,
            [new TouchStep(point.X, point.Y, now, deadline, deadline + hold, true, holdMs)], pressed, timing));
    }
}

internal enum WorkshopPanel { None, Hub, Challenges, Details, Tasks }

internal sealed class GameScreenReader : IDisposable
{
    private const string RegionalRoomFailed = "regional-boss/join-room-failed";
    private const string RegionalRoomFull = "regional-room-full";
    private static readonly (string Name, double Scale)[] BountyFullNotices =
    [
        ("bounty-room-full", 1), ("bounty-full-94", .94), ("bounty-full-106", 1.06),
        ("bounty-full-89", .89), ("bounty-full-112", 1.12), ("bounty-full-84", .84),
        ("bounty-full-118", 1.18), ("bounty-full-124", 1.24)
    ];
    // Bounds of all the join-feedback template search areas below, including the started tail.
    private static readonly Rect RegionalFeedbackArea = new(420, 220, 445, 116);
    private readonly Dictionary<string, ScreenTemplate> templates = new(StringComparer.Ordinal);
    private Action? loadWarmSnowGear;
    private readonly ScreenMatcher matcher = new();
    internal ScreenMatcher PreparedMatcher => matcher;
    private readonly Mat matches = new();
    private Mat gray => matcher.Gray;
    private readonly WeekendModel? brawlHud;
    private FrameStamp? weekendFrame;
    private readonly Mat? regionalFeedbackPrevious, regionalFeedbackUpright, regionalFeedbackGray;
    private bool regionalFeedbackBottomUp, regionalFeedbackIncludesBounty;
    private JoinFeedback regionalFeedbackResult;
    private readonly Mat intelligenceEvidence = new();
    private IntelligenceScreen lastIntelligence;
    private readonly bool navigation;
    private readonly bool bossOnly;
    private readonly HayabusaPlayer? player;
    private readonly HayabusaObjectModel? attacks;
    private readonly HayabusaGuidance? guidance;
    private readonly bool monthly;
    private readonly bool freeAttempts;
    private readonly bool limited;
    private readonly bool house;
    private readonly bool friends;
    private readonly bool petPatrol;

    private const string FriendsCaption = "daily-cleanup/friend-home-label";
    private const string ActivitiesCaption = "daily-cleanup/home-activities-caption";
    private const string PetCaption = "daily-cleanup/home-pet-caption";
    private readonly bool shops;

    public GameScreenReader(string assets, bool navigation = false, HayabusaPlayer? player = null,
        bool monthly = false, bool freeAttempts = false, bool limited = false, bool house = false,
        bool friends = false, bool petPatrol = false, bool village = false, bool shops = false,
        bool arena = false, bool bountyBoard = false, bool reverseBounty = false, bool dailyBounty = false,
        HayabusaObjectModel? attacks = null, bool intelligence = false, bool bossOnly = false, bool systemControlsOnly = false,
        bool mailbox = false, bool regionalChat = false, bool familyBossRoom = false, bool abyssResult = false,
        bool workshop = false, bool weekendOni = false, bool teamInviteButtons = false, bool rewardSplash = false,
        bool weekendBrawl = false, WeekendModel? brawlHud = null, bool warmSnow = false)
    {
        this.brawlHud = brawlHud;
        this.navigation = navigation;
        this.bossOnly = bossOnly;
        this.player = player;
        this.attacks = attacks;
        guidance = attacks is null ? null : new(assets);
        this.monthly = monthly;
        this.freeAttempts = monthly || freeAttempts || limited || house || friends || village || shops;
        this.limited = limited;
        this.house = house;
        this.friends = friends;
        this.petPatrol = petPatrol;
        try
        {
            // Navigation and shop incident replays can predate these system controls.
            if (systemControlsOnly || (navigation || shops) &&
                File.Exists(Path.Combine(assets, "daily-cleanup/festival-close.png")))
            {
                Add("daily-cleanup/festival-close", new(1090, 70, 150, 112), .94, 22, foreground: true);
                foreach (var (suffix, scale) in FestivalSizes)
                {
                    Rect row = new(400, 242, 590, 256);
                    Add("daily-cleanup/festival-free", row, .94, 14, alias: "festival-free" + suffix, scale: scale);
                    Add("daily-cleanup/festival-sold", row, .93, 24, alias: "festival-sold" + suffix, scale: scale);
                }
            }
            if (navigation || systemControlsOnly)
            {
                Add("startup-login", new(500, 470, 300, 90), .93, 25);
                Add("startup-server", new(620, 390, 230, 80), .93, 25);
                if (systemControlsOnly)
                {
                    // The source capture shows the game at half the SDK resolution.
                    AddWinterSignInTemplates();
                    Add("startup-restart-title", new(490, 278, 250, 62), .92, 28);
                    Add("startup-restart-message", new(450, 358, 380, 61), .92, 28);
                    Add("startup-restart-button", new(535, 492, 202, 57), .92, 25);
                    Add("startup-update-title", new(440, 218, 375, 142), .74, 43, scale: 2);
                    Add("startup-update-download", new(385, 295, 350, 145), .78, 43, scale: 2);
                    Add("startup-update-confirm", new(680, 443, 265, 135), .80, 30, scale: 2);
                    Add("intelligence/navigation-home", new(730, 570, 270, 135), .94, 28);
                    Add("intelligence/navigation-home-summon", new(180, 600, 590, 120), .94, 28);
                    Add("invite-family-boss-title", new(495, 182, 307, 64), .94, 25);
                    // The sender shifts horizontally with the popup. Exclude the player name below it.
                    Rect sender = new(80, 197, 185, 49);
                    Add("invite-family-label", sender, .94, 25);
                    Add("invite-label", sender, .94, 25);
                    AddInvitationButtons();
                    return;
                }
            }
            Add("training-title", new(80, 0, 240, 110), .95, 25);
            Add("training-parameters", new(1130, 0, 150, 125), .95, 25);
            Add("startup-home", new(700, 540, 300, 150), .92, 25);
            if (navigation && !warmSnow) loadWarmSnowGear = AddWarmSnowGear;
            if (warmSnow)
            {
                Add("warm-snow/home-entry", new(867, 537, 143, 68), .91, 29);
                Add("warm-snow/hall-title", new(112, 15, 219, 85), .93, 28);
                Add("warm-snow/hall-card", new(221, 118, 280, 97), .92, 28);
                Add("warm-snow/landing-title", new(115, 15, 310, 105), .93, 28);
                Add("warm-snow/solo", new(365, 248, 97, 198), .90, 30);
                Add("warm-snow/temple", new(150, 70, 194, 47), .85, 18);
                Add("warm-snow/difficulty-open", new(0, 165, 1280, 106), .90, 30);
                Add("warm-snow/difficulty-banner", new(465, 66, 129, 96), .90, 32);
                Add("warm-snow/difficulty-close", new(1145, 67, 87, 81), .89, 33);
                Add("warm-snow/difficulty-fine", new(578, 77, 125, 86), .91, 30);
                Add("warm-snow/difficulty-keep", new(530, 579, 222, 51), .90, 30);
                Add("warm-snow/difficulty-select", new(540, 579, 199, 51), .90, 30);
                Add("warm-snow/difficulty-left", new(25, 351, 58, 83), .85, 38);
                AddFixedExitTemplate("warm-snow/multi-entry", new(824, 258, 81, 184), .89);
                AddFixedExitTemplate("warm-snow/multi-title", new(82, 10, 204, 91), .91);
                AddFixedExitTemplate("warm-snow/multi-daily-damage", new(494, 144, 150, 70), .93);
                AddFixedExitTemplate("warm-snow/multi-tier-400", new(1043, 217, 82, 32), .91);
                if (File.Exists(Path.Combine(assets, "warm-snow/multi-reward-claimed.png")))
                    Add("warm-snow/multi-reward-claimed", new(652, 163, 61, 45), .93, 10);
                AddFixedExitTemplate("warm-snow/multi-join", new(1023, 302, 88, 299), .88);
                AddFixedExitTemplate("warm-snow/multi-refresh", new(960, 251, 138, 49), .89);
                AddFixedExitTemplate("warm-snow/multi-join-full", new(448, 237, 390, 42), .93);
                AddFixedExitTemplate("warm-snow/multi-join-failed", new(509, 237, 264, 42), .93);
                AddFixedExitTemplate("warm-snow/multi-refresh-cooldown", new(975, 258, 87, 39), .92);
                AddFixedExitTemplate("warm-snow/multi-room-three", new(935, 307, 78, 264), .92);
                AddFixedExitTemplate("warm-snow/multi-room-four", new(935, 307, 78, 264), .92);
                AddFixedExitTemplate("warm-snow/multi-buff-title", new(540, 65, 210, 48), .93);
                AddFixedExitTemplate("warm-snow/multi-buff-select", new(177, 530, 930, 82), .91);
                AddFixedExitTemplate("warm-snow/multi-buff-rage", new(160, 376, 956, 60), .94);
                AddFixedExitTemplate("warm-snow/multi-buff-shuriken", new(160, 376, 956, 60), .94);
                AddFixedExitTemplate("warm-snow/multi-he-luo-portrait", new(370, 21, 83, 62), .92);
                AddFixedExitTemplate("warm-snow/multi-room", new(106, 18, 205, 68), .91);
                AddFixedExitTemplate("warm-snow/multi-ready", new(1054, 630, 120, 66), .93);
                AddFixedExitTemplate("warm-snow/multi-readied", new(1016, 626, 195, 77), .91);
                AddFixedExitTemplate("warm-snow/multi-result", new(454, 4, 397, 129), .89);
                AddFixedExitTemplate("warm-snow/multi-result-personal", new(323, 392, 249, 66), .91);
                AddFixedExitTemplate("warm-snow/multi-result-return", new(531, 642, 217, 57), .88);
                AddFixedExitTemplate("warm-snow/multi-spectator", new(805, 252, 60, 306), .87);
                AddFixedExitTemplate("warm-snow/multi-battle-emote", new(1178, 388, 102, 115), .85);
                if (File.Exists(Path.Combine(assets, "weekend-brawl/relay-title.png")))
                    Add("weekend-brawl/relay-title", new(482, 36, 305, 70), .90, alias: "warm-snow/multi-relay-title");
                // The reward hint follows its tier slot, including the already-claimed left tiers.
                AddFixedExitTemplate("warm-snow/multi-tooltip", new(232, 137, 631, 72), .90);
                Add("warm-snow/statue-figure", new(0, 142, 1280, 252), .90, 27);
                Add("warm-snow/statue-unlimited-figure", new(0, 80, 1280, 115), .86, 30);
                Add("warm-snow/statue-unlimited", new(80, 165, 1120, 102), .91, 30);
                Add("warm-snow/school-unlimited-title", new(35, 195, 76, 184), .92, 30);
                Add("warm-snow/school-guanri", new(725, 414, 100, 115), .90, 30);
                Add("warm-snow/statue-seven", new(80, 165, 1120, 102), .90, 30);
                Add("warm-snow/school-title", new(35, 195, 76, 184), .90, 30);
                Add("warm-snow/school-shadow", new(725, 414, 100, 115), .90, 30);
                Add("warm-snow/school-select", new(820, 523, 208, 69), .90, 30);
                Add("warm-snow/school-close", new(1098, 114, 85, 84), .90, 30);
                Add("warm-snow/school-confirm-title", new(520, 222, 240, 59), .90, 30);
                Add("warm-snow/school-confirm", new(526, 432, 224, 69), .90, 30);
                Add("warm-snow/temple-gate", new(90, 285, 210, 226), .90, 30);
                Add("warm-snow/room-time", new(113, 71, 171, 46), .84, 26);
                Add("warm-snow/room-blue", new(726, 20, 75, 72), .90, 30);
                Add("warm-snow/room-menu", new(1176, 15, 92, 79), .90, 30);
                Add("warm-snow/room-chest", new(300, 442, 683, 168), .90, 30);
                Add("warm-snow/room-soul-vessel", new(405, 365, 765, 233), .90, 30);
                Add("warm-snow/loot-book", new(130, 476, 950, 166), .90, 30);
                Add("warm-snow/loot-refine-bowl", new(80, 418, 1100, 172), .93, 26);
                Add("warm-snow/loot-refine-pickup", new(80, 418, 1100, 172), .93, 26);
                Add("warm-snow/loot-relic-right", new(90, 434, 1090, 154), .955, 25);
                Add("warm-snow/loot-relic", new(77, 423, 1100, 205), .90, 30);
                Add("warm-snow/book-title", new(546, 60, 185, 63), .91, 30);
                Add("warm-snow/book-confirm-enabled", new(530, 652, 350, 56), .92, 30);
                Add("warm-snow/book-rage", new(170, 362, 940, 51), .92, 32);
                Add("warm-snow/book-defense", new(170, 362, 940, 51), .94, 32);
                Add("warm-snow/talent-upgrade", new(125, 225, 1030, 411), .91, 26);
                Add("warm-snow/talent-cost-soul", new(125, 195, 1030, 407), .91, 26);
                Add("warm-snow/talent-zero", new(1138, 28, 61, 33), .95, 25);
                Add("warm-snow/talent-wallet", new(1047, 10, 75, 66), .92, 26);
                Add("warm-snow/book-empty", new(175, 209, 930, 150), .91, 30);
                Add("warm-snow/book-vigor", new(175, 209, 930, 150), .91, 30);
                Add("warm-snow/book-under", new(175, 209, 930, 150), .91, 30);
                Add("warm-snow/book-fly", new(175, 209, 930, 150), .91, 30);
                Add("warm-snow/book-frenzy", new(175, 209, 930, 150), .91, 30);
                Add("warm-snow/gear-current-empty", new(402, 132, 145, 64), .92, 24);
                AddWarmSnowGear();
                Add("warm-snow/portal-relic", new(0, 250, 1280, 189), .91, 30);
                Add("warm-snow/portal-book", new(0, 250, 1280, 190), .91, 30);
                Add("warm-snow/portal-soul", new(0, 250, 1280, 190), .91, 30);
                Add("warm-snow/portal-healing", new(0, 344, 1280, 95), .93, 30);
                Add("warm-snow/clear-guide-dialog", new(0, 232, 1280, 126), .95, 29);
                Add("warm-snow/clear-guide-npc", new(0, 389, 1280, 108), .88, 26);
                Add("warm-snow/clear-confirm-title", new(560, 220, 154, 58), .94, 26);
                Add("warm-snow/clear-confirm-prompt", new(385, 272, 275, 65), .94, 26);
                Add("warm-snow/clear-confirm-button", new(522, 422, 236, 80), .94, 27);
                Add("warm-snow/rest-statue", new(110, 288, 1120, 156), .92, 30);
                Add("warm-snow/label-boss", new(0, 343, 1280, 134), .91, 30);
                Add("warm-snow/label-guardian", new(0, 345, 1280, 151), .91, 30);
                Add("warm-snow/label-thunder", new(0, 345, 1280, 151), .91, 30);
                Add("warm-snow/label-bat", new(0, 345, 1280, 151), .91, 30);
                Add("warm-snow/chapter-guide-dialog", new(0, 219, 1280, 150), .96, 22);
                Add("warm-snow/chapter-guide", new(0, 393, 1280, 98), .92, 29);
                Add("warm-snow/chapter-title", new(530, 220, 210, 66), .95, 23);
                Add("warm-snow/chapter-enter", new(521, 422, 245, 85), .94, 25);
                Add("warm-snow/boss-confirm-title", new(550, 219, 177, 70), .94, 24);
                Add("warm-snow/boss-confirm-prompt", new(386, 280, 253, 54), .94, 24);
                Add("warm-snow/boss-confirm-enter", new(540, 428, 220, 81), .94, 24);
                Add("warm-snow/warning-title", new(527, 220, 222, 64), .90, 30);
                Add("warm-snow/warning-go", new(642, 434, 235, 73), .90, 30);
                Add("warm-snow/motion-slide", new(144, 586, 119, 80), .89, 34);
                Add("warm-snow/motion-jump", new(1045, 572, 99, 105), .89, 34);
                Rect ropeLeft = new(143, 583, 97, 95), ropeRight = new(1045, 582, 94, 91);
                Add("warm-snow/motion-down", ropeLeft, .89, 34);
                Add("warm-snow/motion-up", ropeRight, .89, 34);
                // The shadow effect darkens the reversed arrows. Keep an absolute brightness
                // limit and require a stronger shape match on both sides of this layout.
                Add("warm-snow/motion-up", ropeLeft, .96, 44, alias: "warm-snow/left-up");
                Add("warm-snow/motion-down", ropeRight, .96, 44, alias: "warm-snow/right-down");
                AddFixedExitTemplate("warm-snow/skill-flight-ready", new(272, 495, 76, 80), .93);
                AddFixedExitTemplate("warm-snow/skill-flight-dark", new(272, 495, 76, 80), .93);
                AddFixedExitTemplate("warm-snow/guanri-flight", new(278, 494, 62, 35), .92);
                AddFixedExitTemplate("warm-snow/guanri-infinity", new(284, 518, 46, 36), .91);
                AddFixedExitTemplate("warm-snow/wuxiang-ready", new(934, 497, 71, 70), .90);
                Add("warm-snow/skill-shadow", new(930, 495, 84, 87), .88, 35);
                Add("warm-snow/skill-swords", new(933, 493, 82, 86), .88, 35);
                Add("warm-snow/skill-swords-cooldown-top", new(947, 493, 57, 31), .67, 18);
                Add("warm-snow/result-title", new(111, 243, 85, 202), .89, 26);
                Add("warm-snow/result-return", new(519, 635, 240, 70), .89, 26);
                Add("warm-snow/talent-life", new(104, 493, 196, 140), .89, 26);
                Add("warm-snow/talent-return", new(671, 623, 232, 90), .89, 26);
                Add("warm-snow/exit-title", new(574, 139, 133, 78), .89, 26);
                Add("warm-snow/exit-temporary", new(554, 378, 168, 72), .89, 26);
                Add("warm-snow/tasks-icon", new(1050, 25, 100, 100), .93, 28);
                Add("warm-snow/tasks-title", new(551, 101, 170, 60), .93, 28);
                Add("warm-snow/tasks-achievements", new(551, 353, 170, 70), .93, 28);
                Add("warm-snow/daily-claim", new(0, 0, 1, 1), .92, 24);
                Add("warm-snow/daily-claimed", new(0, 0, 1, 1), .92, 28);
                Add("warm-snow/reward-snowflake", new(560, 406, 159, 69), .93, 27);
                Add("warm-snow/reward-confirm", new(575, 614, 131, 62), .92, 29);
                Add("warm-snow/tasks-close", new(1146, 68, 92, 84), .92, 27);
                Add("warm-snow/daily-relic-row", new(289, 180, 305, 157), .94, 27);
                Add("warm-snow/daily-monster-row", new(289, 180, 285, 157), .94, 27);
            }
            if (regionalChat)
            {
                Add("regional-boss/home-chat", new(16, 387, 78, 131), .94, 29);
                // The toast stretches as it appears. Match the distinctive words inside both scan areas.
                Add(RegionalRoomFailed, new(495, 229, 290, 61), .88, 40, crop: new(138, 0, 117, 33));
                // Only the four characters 人数已满. The banner briefly shrinks, then overshoots.
                foreach (var (name, scale) in new[] { (RegionalRoomFull, 1d),
                    ("regional-full-small", .96), ("regional-full-large", 1.04) })
                    Add("warm-snow/multi-join-full", new(495, 229, 145, 61), .81,
                        alias: name, crop: new(54, 0, 106, 28), scale: scale);
                regionalFeedbackPrevious = new();
                regionalFeedbackUpright = new();
                regionalFeedbackGray = new();
            }
            if (familyBossRoom)
            {
                Add("family-boss/board-title", new(98, 0, 313, 85), .93, 23);
                Add("family-boss/courtyard-entry", new(132, 103, 198, 127), .83, 21);
                Add("family-boss/courtyard-entry-warm", new(132, 103, 198, 127), .81, 21);
                Add("family-boss/room-title", new(99, 10, 199, 75), .94, 21);
                Add("family-boss/room-wait", new(1040, 614, 178, 64), .94, 20);
                Add("family-boss/invite-slot", new(345, 299, 85, 78), .95, 16);
                Add("family-boss/victory", new(438, 0, 411, 166), .91, 25);
                Add("family-boss/weekly-complete", new(298, 554, 368, 82), .93, 23);
            }
            if (abyssResult)
                Add("abyss/result-continue", new(511, 607, 260, 55), .93, 25);
            if (workshop)
            {
                Add("workshop/home-entry", new(101, 450, 93, 48), .94, 23);
                Add("workshop/hall-card", new(224, 120, 1056, 114), .90, 24);
                Add("workshop/title", new(99, 15, 226, 70), .95, 21);
                Add("workshop/tab", new(40, 428, 148, 55), .95, 22);
                Add("workshop/challenges", new(299, 101, 449, 106), .93, 26);
                Add("workshop/task-icon", new(1021, 4, 86, 92), .94, 23);
                Add("workshop/challenge", new(377, 637, 75, 45), .95, 20);
                Add("workshop/tasks", new(566, 70, 166, 54), .95, 22);
                Add("workshop/ten-games", new(350, 147, 400, 445), .93);
                Add("workshop/claimed", new(929, 470, 110, 49), .94, 22);
                Add("workshop/detail", new(1058, 421, 141, 46), .94, 21);
                Add("workshop/solo", new(1112, 656, 133, 53), .95, 22);
            }
            if (weekendOni)
            {
                Add("weekend-oni/hall-card", new(224, 120, 1056, 113), .93, 25);
                Add("weekend-oni/hall-open", new(1164, 633, 84, 48), .92, 24);
                Add("weekend-oni/intro", new(315, 120, 411, 169), .94, 24);
                Add("weekend-oni/enter", new(1000, 609, 142, 55), .95, 21);
                Add("weekend-oni/lobby-title", new(88, 5, 321, 115), .94, 24);
                Add("weekend-oni/lobby-ranks", new(1108, 113, 140, 48), .95, 23);
            }
            if (mailbox)
            {
                Add("daily-cleanup/mail-title", new(584, 65, 117, 60), .94, 26);
                Add("daily-cleanup/mail-empty", new(110, 380, 214, 90), .93, 27);
                Add("daily-cleanup/mail-claim", new(977, 561, 178, 68), .93, 27);
                Add("daily-cleanup/mail-claimed", new(977, 561, 178, 68), .94, 27);
                Add("daily-cleanup/mail-bulk", new(244, 596, 154, 66), .93, 26);
                Add("daily-cleanup/mail-no-attachment", new(474, 220, 343, 79), .94, 28);
                Add("daily-cleanup/mail-payout", new(495, 64, 292, 108), .94, 27);
            }
            if (mailbox || rewardSplash)
                Add("daily-cleanup/mail-confirm", new(577, 606, 122, 75), .94, 26);
            Add("battle-slide", new(110, 570, 170, 130), .85);
            Add("battle-down", new(110, 570, 170, 130), .90);
            Add("battle-jump", new(1010, 550, 180, 150), .85);
            if (monthly || this.freeAttempts)
            {
                if (monthly)
                    Add("daily-cleanup/check", new(0, 0, 1, 1), .86);
                Add("daily-cleanup/monthly-sidebar", new(20, 130, 230, 90), .92, 28);
                Add("daily-cleanup/monthly", new(130, 20, 970, 205), .92, 28);
                if (monthly)
                {
                    Add("daily-cleanup/home-monthly", new(10, 150, 93, 250), .92, 28);
                    AddHomeCaption(ActivitiesCaption, new(21, 289, 65, 35), .96);
                }
                Add("daily-cleanup/reward-continue", new(500, 640, 300, 75), .92, 28);
                Add("daily-cleanup/reward", new(300, 0, 600, 180), .92, 28);
                Add("daily-cleanup/reward-banner", new(500, 50, 290, 125), .94, 28);
                Add("daily-cleanup/confirm", new(200, 560, 550, 155), .92, 28);
            }
            if (navigation || this.freeAttempts)
            {
                Add("intelligence/navigation-home", new(730, 570, 270, 135), .94, 28);
                Add("intelligence/navigation-home-summon", new(180, 600, 590, 120), .94, 28);
                Add("daily-cleanup/home", new(180, 600, 590, 120), .90, 28);
            }
            if (this.freeAttempts)
            {
                Add("daily-cleanup/summon", new(0, 0, 220, 110), .92, 28);
                Add("daily-cleanup/summon-guide", new(620, 220, 200, 80), .94, 28);
                Add("daily-cleanup/weapon", new(800, 70, 480, 190), .92, 28);
                Add("daily-cleanup/vault", new(800, 70, 480, 190), .92, 28);
                Add("daily-cleanup/weapon-entry", new(20, 95, 260, 505), .94, 28);
                Add("daily-cleanup/gold-vault-entry", new(20, 95, 260, 505), .94, 28);
                Add("daily-cleanup/weapon-free", new(620, 610, 330, 85), .95, 28);
                Add("daily-cleanup/weapon-result-confirm", new(422, 640, 82, 48), .93, 20);
                Add("daily-cleanup/weapon-result-repeat", new(816, 640, 132, 49), .93, 20);
                Add("daily-cleanup/curse-result-repeat", new(810, 638, 145, 59), .93, 20);
                Add("daily-cleanup/curse", new(0, 0, 500, 120), .92, 28);
                Add("daily-cleanup/curse-free", new(300, 590, 265, 70), .95, 28);
                Add("daily-cleanup/prayer", new(0, 0, 470, 120), .92, 28);
                Add("daily-cleanup/blessing-free", new(185, 620, 255, 70), .95, 28);
                Add("daily-cleanup/blessing-free", new(220, 643, 181, 47), .92, 28,
                    alias: "blessing-expanded", scale: 1.12);
                Add("daily-cleanup/family-welcome-members", new(1000, 0, 140, 90), .98, foreground: true);
                Add("daily-cleanup/family", new(330, 390, 155, 165), .92,
                    crop: new Rect(5, 11, 29, 29), foreground: true);
            }
            if (limited)
                AddWinterSignInTemplates();
            if (petPatrol)
            {
                Add("daily-cleanup/pet-home-label", new(50, 130, 295, 480), .93, 22);
                AddHomeCaption(PetCaption, new(101, 299, 81, 34), .95);
                if (!navigation)
                    AddPetPageTemplates();
                Add("daily-cleanup/pet-exp-reward", new(239, 595, 108, 109), .96, 28);
            }
            if (arena)
            {
                Add("daily-cleanup/duel-arena-menu", new(275, 105, 330, 145), .92, 28);
                AddFixedExitTemplate("family-war/list-back", new(8, 4, 96, 88), .96);
                Add("daily-cleanup/arena-previous-coins-title", new(451, 74, 378, 76), .94, 28);
                Add("daily-cleanup/arena-previous-coins-label", new(571, 406, 144, 67), .94, 28);
            }
            if (this.freeAttempts)
            {
                Add("daily-cleanup/friend-guide", new(243, 300, 382, 57), .97, 28);
                Add("daily-cleanup/friend-rice-title", new(580, 26, 160, 50), .92, 28);
                Add("daily-cleanup/friend-list", new(112, 10, 128, 73), .92, 28);
                Add("daily-cleanup/friend-inbox-entry", new(1170, 20, 98, 85), .92, 28);
                Add("daily-cleanup/rank-preview", new(120, 0, 300, 110), .92, 28);
                AddFixedExitTemplate("daily-cleanup/rank-current-preview-corner", new(967, 4, 265, 84), .93);
                AddFixedExitTemplate("daily-cleanup/rank-current-preview-paper", new(1050, 164, 144, 81), .93);
                AddFixedExitTemplate("daily-cleanup/rank-preview-next", new(1053, 660, 197, 60), .93);
                Add("daily-cleanup/rank", new(120, 0, 200, 110), .92, 28);
                Add("daily-cleanup/hall", new(0, 0, 400, 120), .92, 28);
                Add("daily-cleanup/trial", new(0, 0, 470, 120), .92, 28);
                Add("daily-cleanup/shop", new(80, 0, 320, 110), .92, 28);
                Add("daily-cleanup/limited-shop", new(80, 0, 370, 110), .92, 28);
                Add("daily-cleanup/daily-shop", new(80, 0, 370, 110), .92, 28);
                Add("daily-cleanup/bounty-tab", new(1080, 330, 200, 90), .92, 28);
            }
            if (shops)
            {
                Add("daily-cleanup/purchase-label", new(500, 450, 380, 268), .95, 17);
                Add("daily-cleanup/shop-guide", new(250, 280, 770, 100), .94, 28);
                Add("daily-cleanup/shop-guide", new(330, 297, 210, 68), .98, 28,
                    alias: "limited-shop-guide", crop: new(99, 5, 121, 33));
                Add("daily-cleanup/shop-stone-guide", new(250, 280, 770, 100), .94, 28);
                foreach (string name in new[] { "coin-buy", "coin-slot", "coin-bounty", "coin-store", "coin-spent" })
                    Add("daily-cleanup/" + name, new(0, 0, 1, 1), .94, 28);
                Add("daily-cleanup/bounty-d-title", new(0, 127, 1080, 73), .975, 20);
                Add("daily-cleanup/bounty-c-title", new(0, 127, 1080, 73), .975, 20);
            }
            this.shops = shops;
            if (village)
            {
                Add("daily-cleanup/trial-hall-title", new(0, 117, FrameLoop.Width, 102), .90, 28,
                    foreground: true, foregroundCutoff: 155);
                Add("daily-cleanup/food-4", new(1175, 27, 47, 40), .98, 28);
                Add("daily-cleanup/food-9", new(1175, 27, 47, 40), .98, 28);
            }
            if (friends)
            {
                Add("daily-cleanup/friend-home", new(10, 320, 84, 98), .92, 28);
                AddHomeCaption(FriendsCaption, new(24, 378, 56, 29), .96);
                Add("daily-cleanup/friend-rice-claim", new(0, 0, 1, 1), .91, 28);
                Add("daily-cleanup/friend-rice-envelope", new(0, 0, 1, 1), .92, 28);
                Add("daily-cleanup/friend-row-gift", new(0, 0, 1, 1), .92, 28);
                Add("daily-cleanup/friend-rice-return", new(326, 625, 205, 54), .92, 28);
                Add("daily-cleanup/friend-rice-collect", new(810, 625, 202, 55), .92, 28);
            }
            // Other daily tasks can begin on the house page after the previous task.
            if (monthly || this.freeAttempts)
            {
                Add("daily-cleanup/house", new(1067, 76, 100, 40), .94, 22,
                    alias: "house-catalog", crop: new(0, 22, 73, 21), foreground: true);
                Add("daily-cleanup/house", new(1170, 76, 98, 40), .94, 22,
                    alias: "house-shop", crop: new(100, 22, 70, 21), foreground: true);
                if (house || navigation && File.Exists(Path.Combine(assets, "daily-cleanup/house-rice-shortage.png")))
                {
                    Add("daily-cleanup/house-rice-shortage", new(465, 346, 350, 50), .97, 9);
                    Add("daily-cleanup/house-cancel", new(422, 503, 95, 53), .96, 15);
                    Add("daily-cleanup/house-confirm", new(762, 502, 94, 54), .96, 15);
                    Add("daily-cleanup/house-picker", new(70, 515, 132, 48), .95, 18);
                    Add("daily-cleanup/house-start", new(1010, 636, 186, 62), .95, 18);
                    Add("daily-cleanup/house-fee", new(489, 346, 305, 49), .97, 9);
                    Add("daily-cleanup/house-fee", new(599, 354, 18, 33), .96, 10,
                        alias: "house-five", crop: new(106, 5, 14, 27));
                }
                if (house)
                {
                    Add("daily-cleanup/house-complete", new(270, 590, 150, 125), .94, 15, foreground: true);
                    Add("daily-cleanup/house-idle", new(271, 673, 98, 38), .95, 20, foreground: true);
                }
            }
            if (navigation || dailyBounty)
                Add("hayabusa-defeat", new(508, 36, 256, 136), .95, 28);
            if (navigation)
            {
                Add("startup-network", new(480, 240, 320, 100), .92, 25);
                Add("startup-hall-title", new(80, 0, 300, 110), .93, 30);
                Add("startup-hall-bounty", new(910, 100, 330, 120), .92, 30);
                AddFixedExitTemplate("daily-cleanup/nav-abyss-title", new(96, 10, 254, 80), .93);
                AddFixedExitTemplate("daily-cleanup/nav-abyss-back", new(8, 7, 90, 92), .94);
                AddPetPageTemplates();
                AddFixedExitTemplate("daily-cleanup/nav-quiz-title", new(106, 6, 312, 77), .93);
                AddFixedExitTemplate("daily-cleanup/nav-quiz-back", new(17, 3, 86, 87), .94);
                Add("board-title", new(80, 0, 340, 120), .95, 30);
                Add("refresh", new(1040, 120, 210, 100), .92);
                Add("prepared", new(940, 610, 330, 106), .92);
                Add("ready", new(940, 610, 330, 106), .92);
                Add("result-title", new(540, 40, 280, 95), .92);
                Add("result-confirm", new(500, 620, 300, 100), .92);
            }
            if (weekendBrawl || navigation && File.Exists(Path.Combine(assets, "weekend-brawl", "lobby-title.png")) &&
                File.Exists(Path.Combine(assets, "weekend-brawl", "start.png")))
            {
                Add("weekend-brawl/lobby-title", new(74, 0, 310, 120), .90, 29);
                Add("weekend-brawl/start", new(857, 595, 405, 122), .91, 27);
            }
            if (navigation && File.Exists(Path.Combine(assets, "weekend-brawl", "intro-title.png")) &&
                File.Exists(Path.Combine(assets, "weekend-brawl", "intro-enter.png")))
            {
                Add("weekend-brawl/intro-title", new(330, 119, 415, 162), .91, 27);
                Add("weekend-brawl/intro-enter", new(935, 598, 280, 79), .92, 25);
                foreach (string guide in new[] { "guide-first", "guide-next" })
                    if (File.Exists(Path.Combine(assets, "weekend-brawl", guide + ".png")))
                        Add("weekend-brawl/" + guide, new(969, 625, 266, 64), .92, 25);
            }
            if (weekendBrawl || navigation)
            {
                foreach (var (name, bounds, score, error) in new (string, Rect, double, double)[]
                {
                    ("battle-end", new(468, 300, 344, 152), .92, 30),
                    ("end-continue", new(435, 610, 412, 107), .91, 29),
                    ("result-points", new(670, 469, 363, 151), .91, 28),
                    ("result-confirm", new(924, 604, 324, 112), .91, 27),
                    ("trail-finish", new(1107, 122, 151, 77), .92, 25),
                    ("trail-return", new(529, 632, 224, 72), .92, 25),
                    ("chest-title", new(545, 84, 202, 59), .92, 25),
                    ("chest-silver", new(229, 542, 141, 60), .92, 25),
                    ("chest-reward", new(548, 84, 185, 61), .92, 25),
                    ("chest-confirm", new(522, 602, 235, 83), .92, 25)
                })
                    if (File.Exists(Path.Combine(assets, "weekend-brawl", name + ".png")))
                        Add("weekend-brawl/" + name, bounds, score, error);
            }
            if (weekendBrawl)
            {
                Add("weekend-brawl/hall-card", new(0, 110, 1280, 161), .92, 29);
                Add("weekend-brawl/match-title", new(423, 200, 447, 155), .91, 29);
                Add("weekend-brawl/match-confirm", new(480, 409, 329, 143), .93, 25);
                Add("weekend-brawl/track-flag", new(722, 4, 275, 103), .91, 28);
                if (File.Exists(Path.Combine(assets, "weekend-brawl", "jump-rabbit.png")))
                    Add("weekend-brawl/jump-rabbit", new(1010, 560, 165, 145), .90, 26,
                        foreground: true, foregroundCutoff: 198, dilation: 5);
                if (File.Exists(Path.Combine(assets, "hayabusa-right-up.png")))
                    Add("hayabusa-right-up", new(1010, 550, 180, 165), .84, 35, alias: "weekend-brawl/rope-up");
                foreach (var (name, bounds) in new (string, Rect)[] {
                    ("queue", new(518, 238, 132, 53)), ("prepare", new(165, 26, 223, 51)),
                    ("deck", new(569, 449, 167, 49)), ("relay-title", new(482, 36, 305, 70)),
                    ("relay-skip", new(568, 679, 144, 41)), ("deck-timer", new(17, 42, 111, 43)),
                    ("deck-empty", new(625, 279, 292, 80)), ("equip-card", new(795, 534, 255, 73)),
                    ("shop-title", new(537, 20, 214, 98)),
                    ("chest-help", new(826, 1, 124, 109)), ("chest-ready", new(690, 631, 103, 86)) })
                    if (File.Exists(Path.Combine(assets, "weekend-brawl", name + ".png")))
                        Add("weekend-brawl/" + name, bounds, .92, 25);
                if (File.Exists(Path.Combine(assets, "weekend-brawl", "shop-title.png")))
                    Add("weekend-brawl/shop-title", new(537, 20, 214, 98), .72, 29,
                        alias: "weekend-brawl/shop-title-large", foreground: true, scale: 1.11, foregroundCutoff: 165);
                foreach (var (id, _) in WeekendBrawl.ShopCardIcons)
                {
                    string key = "weekend-brawl/shop-card-" + id;
                    if (!File.Exists(Path.Combine(assets, key + ".png"))) continue;
                    var strip = new Rect(175, 304, 875, 116);
                    Add(key, strip, .85);
                    Add(key, strip, .85, alias: key + "-large", scale: 1.11);
                    Add(key, strip, .85, alias: key + "-small", scale: .90);
                }
                foreach (string name in new[] { "strength", "shield", "ice", "substitute", "ghost", "charge", "barrage", "trap", "break" })
                    if (File.Exists(Path.Combine(assets, "weekend-brawl", "card-" + name + ".png")))
                        Add("weekend-brawl/card-" + name, new(624, 602, 529, 31), .93, 23);
            }
            if (bountyBoard)
            {
                Add("bounty-daily/order-title", new(90, 0, 350, 110), .92, 28);
                // The channel's floating icon can cover the top half of this title.
                Add("bounty-daily/order-title", new(95, 42, 291, 50), .92, 28,
                    alias: "bounty-daily/order-title-lower", crop: new(0, 28, 262, 39));
                Add("bounty-daily/order-locked-title", new(90, 0, 350, 110), .94, 28);
                Add("join", new(0, 0, 1, 1), .95, 28);
                Add("join-bottom", new(0, 0, 1, 1), .95, 28);
                Add("bounty-daily/join-daily", new(0, 0, 1, 1), .95, 28);
                Add("join-disbanded", new(420, 220, 445, 75), .92, 28);
                Add("join-closed", new(420, 220, 445, 75), .86, 28);
                Add("battle-word", new(680, 220, 180, 75), .85, 28);
                Add("bounty-daily/order-join-success", new(540, 220, 200, 95), .90, 28);
                Add("bounty-daily/order-join-success", new(540, 220, 200, 95), .90, 28, alias: "order-join-success-early", scale: .84);
                Add("bounty-daily/order-join-success", new(540, 220, 200, 95), .90, 28, alias: "order-join-success-large", scale: 1.25);
                // In “加入失败，队伍人数已满” the same four characters appear
                // to the right of center, unlike the regional room notice.
                foreach (var (name, scale) in BountyFullNotices)
                    Add("warm-snow/multi-join-full", new(640, 220, 220, 75), .82,
                        alias: name, crop: new(54, 0, 106, 28), scale: scale);
                using var notice = Cv2.ImRead(Path.Combine(assets, "bounty-daily/order-join-started.png"), ImreadModes.Grayscale);
                double[] scales = [1, .992, .986, .98, .974, .968];
                Rect words = new(4, 4, notice.Width - 8, 27);
                for (int i = 0; i < scales.Length; i++)
                {
                    Add("bounty-daily/order-join-started", new(420, 225, 445, 70), .88, alias: $"order-join-started-{i}",
                        crop: words, scale: scales[i]);
                }
                Add("bounty-daily/order-join-started", new(558, 310, 164, 26), .80, alias: "order-join-started-tail",
                    crop: words, scale: .365);
            }
            if (teamInviteButtons || reverseBounty || dailyBounty)
                AddInvitationButtons();
            if (reverseBounty || dailyBounty)
            {
                Add("result-boss", new(460, 20, 140, 110), .92);
                Add("invite-label", new(80, 198, 126, 48), .95, 25);
            }
            if (reverseBounty)
            {
                Add("menu-title", new(80, 0, 250, 120), .92, 30);
                Add("menu-reverse", new(900, 410, 320, 130), .92);
            }
            if (dailyBounty)
            {
                Add("bounty-daily/hub-title", new(90, 0, 350, 110), .92, 28);
                Add("bounty-daily/daily-title", new(90, 0, 350, 110), .92, 28);
                Add("bounty-daily/tasks-title", new(500, 155, 260, 70), .95, 28);
                Add("bounty-daily/tasks-close", new(975, 115, 100, 80), .95, 28, crop: new(12, 12, 33, 29));
                Add("bounty-daily/grade-title", new(460, 160, 360, 65), .92, 28);
                Add("bounty-daily/free-title", new(480, 165, 320, 70), .92, 28);
                Add("bounty-daily/free-claim", new(530, 450, 216, 57), .96, 24);
                Add("bounty-daily/own-empty", new(480, 290, 320, 60), .92, 28);
                Add("bounty-daily/leave-title", new(530, 340, 230, 55), .92, 28);
                Add("bounty-daily/leave-room-context", new(1030, 580, 190, 45), .92, 28);
                Add("bounty-daily/room-footer", new(1030, 580, 190, 45), .92, 28);
                Add("bounty-daily/minimum-players", new(970, 620, 300, 90), .92, 28);
                Add("bounty-daily/invite-slot", new(595, 300, 90, 76), .96, 28);
                Add("bounty-daily/recruit-invite", new(1140, 90, 140, 585), .91, 24);
                Add("bounty-daily/recruit-offline", new(1180, 88, 68, 587), .91, 17);
                Add("bounty-daily/channel-selector", new(817, 422, 113, 47), .94, 21);
                foreach (string channel in new[] { "team", "race", "family" })
                    Add("bounty-daily/channel-" + channel, new(1026, 415, 135, 48), .94, 18);
                Add("bounty-daily/channel-send", new(983, 578, 130, 51), .95, 21);
                Add("bounty-daily/order-locked", new(440, 330, 435, 70), .92, 28);
                Add("bounty-daily/daily-result-title", new(600, 50, 250, 80), .92, 28);
                Add("bounty-daily/defeat-confirm", new(575, 513, 132, 60), .94, 24);
                Add("bounty-daily/defeat-damage", new(410, 292, 213, 49), .93, 25);
                Add("bounty-daily/order-result-title", new(570, 49, 255, 74), .96, 28);
                Add("bounty-daily/reward-blank-title", new(550, 120, 185, 65), .95, 28);
                Add("bounty-daily/reward-blank-close", new(500, 610, 290, 70), .95, 28);
                Add("startup-hall-bounty", new(0, 115, 1280, 95), .93, 28, alias: "hall-bounty-label");
                Add("startup-hall-bounty", new(0, 115, 180, 95), .97, 17, alias: "hall-bounty-right-letter",
                    crop: new(115, 3, 69, 73));
                Add("startup-hall-bounty", new(1100, 115, 180, 95), .97, 17, alias: "hall-bounty-left-letter",
                    crop: new(1, 3, 60, 73));
                Add("xumi/hall-entry", new(0, 104, 1280, 128), .92, 25, alias: "hall-before-bounty");
                Add("daily-cleanup/trial-hall-title", new(0, 117, 1280, 102), .92, 25, alias: "hall-after-bounty");
                foreach (string name in new[] { "grade-D", "grade-A", "room-grade-D", "room-grade-A", "rank-A", "result-grade-D" })
                    Add("bounty-daily/" + name, new(0, 0, 1, 1), .96, 28);
                Add("bounty-daily/room-grade-S", new(300, 17, 45, 53), .91, 14);
                Add("bounty-daily/room-grade-A", new(300, 17, 45, 53), .91, 20,
                    alias: "room-letter-A", crop: new(7, 10, 18, 27));
            }
            if (intelligence)
            {
                Add("intelligence/home-title", new(70, 0, 400, 110), .94, 22);
                Add("intelligence/hall-title", new(220, 110, 310, 100), .94, 22);
                Add("intelligence/start", new(480, 520, 330, 90), .94, 22);
                Add("intelligence/daily-title", new(500, 95, 280, 90), .94, 22);
                Add("intelligence/achievement-title", new(500, 155, 280, 400), .94, 22);
                Add("intelligence-tasks/reward-title", new(520, 60, 260, 120), .94, 22);
                Add("intelligence-tasks/reward-medal", new(550, 230, 190, 190), .94, 22);
                Add("intelligence-tasks/reward-medal-daily", new(550, 230, 190, 190), .94, 22);
                Add("intelligence-tasks/reward-confirm", new(570, 590, 160, 100), .94, 22);
                Add("intelligence-tasks/claim-label", new(0, 0, 1, 1), .94, 22);
                Add("intelligence-tasks/claimed-label", new(0, 0, 1, 1), .94, 22);
                Add("intelligence-battle/result-title", new(480, 104, 280, 66), .94, 25);
                Add("intelligence-battle/result-confirm", new(588, 512, 106, 58), .94, 25);
                Add("intelligence-battle/matching", new(595, 535, 95, 57), .94, 25);
                Add("intelligence-battle/round-suffix", new(610, 10, 150, 65), .94, 25);
                Add("intelligence-battle/combat-corner", new(664, 104, 54, 60), .94, 25);
                Add("intelligence-battle/shop-title", new(637, 148, 158, 47), .94, 25);
                Add("intelligence-battle/ready", new(1048, 627, 149, 55), .94, 25);
                Add("intelligence-battle/refresh-one", new(1168, 560, 28, 31), .96, 15);
                foreach (string name in new[] { "plus", "plus-variant", "empty-board", "selected-board", "empty-shop",
                    "empty-board-dark-variant", "empty-board-selected-variant", "empty-shop-blue-variant", "empty-shop-dark-variant" })
                    Add($"intelligence-battle/{name}", new(0, 0, 1, 1), .92, 30);
                for (int i = 0; i < 9; i++)
                {
                    Add($"intelligence-battle/empty-board-{i}", new(0, 0, 1, 1), .88, 32);
                    Add($"intelligence-battle/selected-board-{i}", new(0, 0, 1, 1), .88, 32);
                }
                for (int i = 1; i <= 5; i++)
                    Add($"intelligence-battle/round-{i}", new(581, 15, 34, 54), .92, 22);
            }
            if (guidance is not null)
            {
                Add("hayabusa-name", new(280, 8, 360, 90), .83, 32);
                Add("hayabusa-portrait", new(270, 4, 250, 110), .80, 32);
                Add("hayabusa-shadow-name", new(280, 8, 360, 90), .90, 25);
                Add("hayabusa-shadow-portrait", new(270, 4, 250, 110), .90, 25);
                Add("hayabusa-down", new(80, 550, 230, 165), .82, 35);
                Add("hayabusa-right-up", new(1010, 550, 180, 165), .84, 35);
                Add("hayabusa-right-jump", new(1010, 550, 180, 165), .84, 35);
                Add("hayabusa-right-jump-live", new(1010, 550, 180, 165), .84, 35);
                Add("weapon-ready", new(280, 550, 220, 165), .94, 25);
            }
        }
        catch
        {
            Dispose();
            throw;
        }

        void AddWinterSignInTemplates()
        {
            Add("daily-cleanup/winter-signin-title", new(120, 27, 655, 155), .92, 30);
            // The exchange shop moves the scroll one place right. Exclude the
            // changing banner art around the scroll and the 十日签到 caption.
            Add("daily-cleanup/winter-signin-entry", new(115, 654, 233, 39), .94, 22,
                crop: new(5, 46, 66, 17));
            Add("daily-cleanup/winter-signin-entry", new(115, 607, 233, 60), .94, 22,
                alias: "limited-entry-scroll", crop: new(12, 4, 47, 37));
            Add("daily-cleanup/winter-signin-check", new(0, 0, 1, 1), .93, 40);
            Add("daily-cleanup/winter-signin-check", new(0, 0, 1, 1), .94, 40,
                alias: "limited-check-top", crop: new(0, 0, 45, 19));
            // Keep the two fixed ends of the ticket label, excluding the changing banner name.
            Add("daily-cleanup/winter-signin-gift", new(470, 412, 125, 60), .93, 25,
                alias: "limited-gift-left", crop: new(0, 0, 55, 26));
            Add("daily-cleanup/winter-signin-gift", new(676, 412, 128, 60), .93, 25,
                alias: "limited-gift-right", crop: new(153, 0, 47, 26));
            Add("daily-cleanup/reward-banner", new(507, 58, 266, 107), .93, 28, alias: "limited-reward-banner");
            Add("daily-cleanup/winter-signin-reward-confirm", new(575, 614, 131, 62), .92, 29);
        }

        void AddInvitationButtons()
        {
            Rect accept = new(680, 475, 260, 110), decline = new(340, 475, 270, 110);
            Add("invite-accept", accept, .92);
            Add("invite-decline", decline, .92);
            // The expanded game popup on some instances draws both buttons at 105%.
            Add("invite-accept", accept, .96, alias: "invite-accept-large", scale: 1.05);
            Add("invite-decline", decline, .96, alias: "invite-decline-large", scale: 1.05);
        }

        void AddWarmSnowGear()
        {
            // A navigation-only reader can have an older, incomplete asset set.
            if (!warmSnow && new[] { "gear-page", "gear-menu", "gear-close", "gear-replace", "gear-pick", "gear-empty" }
                .Any(name => !File.Exists(Path.Combine(assets, "warm-snow", name + ".png")))) return;
            Add("warm-snow/gear-page", new(106, 184, 99, 63), .90, 30);
            Add("warm-snow/gear-menu", new(10, 2, 100, 94), .90, 30);
            Add("warm-snow/gear-close", new(1118, 63, 95, 95), .90, 30);
            Add("warm-snow/gear-replace", new(1090, 488, 124, 113), .94, 25);
            Add("warm-snow/gear-pick", new(1089, 484, 127, 122), .90, 30);
            Add("warm-snow/gear-empty", new(104, 100, 104, 470), .90, 30);
        }

        void AddHomeCaption(string name, Rect area, double threshold)
        {
            if (File.Exists(Path.Combine(assets, name + ".png")))
                Add(name, area, threshold, 20, foreground: true, foregroundCutoff: 175, dilation: 1);
        }

        void AddPetPageTemplates()
        {
            AddFixedExitTemplate("daily-cleanup/nav-pet-title", new(119, 1, 197, 85), .93);
            AddFixedExitTemplate("daily-cleanup/nav-pet-back", new(26, 5, 87, 91), .94);
        }

        // Replays can load older asset sets; the current release manifest requires these files.
        void AddFixedExitTemplate(string name, Rect area, double threshold)
        {
            if (File.Exists(Path.Combine(assets, name + ".png")))
                Add(name, area, threshold, maxError: 22);
        }

        void Add(string name, Rect area, double threshold, double? maxError = null, string? alias = null,
            Rect? crop = null, bool foreground = false, double scale = 1, double? foregroundCutoff = null, int dilation = 3)
        {
            string path = Path.Combine(assets, name + ".png");
            var image = Cv2.ImRead(path, ImreadModes.Grayscale);
            if (image.Empty())
            {
                image.Dispose();
                throw new InvalidOperationException($"无法读取识别模板 {path}。");
            }
            if (crop is { } region)
            {
                using var fragment = new Mat(image, region);
                Mat cropped = fragment.Clone();
                image.Dispose();
                image = cropped;
            }
            if (scale != 1)
                Cv2.Resize(image, image, default, scale, scale);
            Mat? mask = null;
            if (foreground)
            {
                Cv2.MinMaxLoc(image, out double low, out double high);
                mask = new Mat();
                Cv2.InRange(image, new Scalar(foregroundCutoff ?? low + .55 * (high - low)), new Scalar(255), mask);
                using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(dilation, dilation));
                Cv2.Dilate(mask, mask, kernel);
            }
            templates.Add(alias ?? name, new(image, area, threshold, maxError, mask));
        }
    }

    public GameScreen ReadBgr(FrameStamp frame, Mat pixels)
    {
        if (pixels.Width == FrameLoop.Width && pixels.Height == FrameLoop.Height &&
            PresetSwitch.IsVisible(pixels, rgba: false))
            return new(frame, GameScene.DefaultPreset);
        matcher.Prepare(pixels, rgba: false);
        return ReadBattleObjects(ReadGray(frame, pixels, rgba: false), pixels, rgba: false);
    }

    public BountyBoard? ReadBountyBoard(FrameStamp frame, Mat upright, IBountyRankMatcher rank, bool reverse, bool rgba)
    {
        matcher.Prepare(upright, rgba);
        return ReadPreparedBountyBoard(frame, upright, rank, reverse, rgba);
    }

    private static readonly ScreenPoint[] BoardBadges = [new(90, 185), new(460, 185), new(830, 185),
        new(90, 361), new(460, 361), new(830, 361)];

    // Only while a verified board is open. On interruption or a page change
    // the caller reads the same frame again through its normal navigation.
    internal unsafe BountyBoard? ReadLiveBountyBoard(FrameStamp frame, ReadOnlySpan<byte> pixels,
        IBountyRankMatcher rank, bool reverse, bool checkRefreshOnCard)
    {
        if (PresetConfirmation.TeamInviteButtonsVisible(pixels)) return null;
        fixed (byte* source = pixels)
        {
            using var capture = Mat.FromPixelData(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, (nint)source);
            if (!reverse && (BountyOwnedOrderPage.IsList(capture, bottomUp: true) ||
                BountyRosterPage.Read(frame, capture, bottomUp: true) is not null)) return null;
            var first = BoardBadges[0];
            // A strong badge match can avoid conversion of unrelated pixels and the
            // reverse board's six-card scan. Verify the same title, filters, toast area
            // and join strip on this frame. Any ambiguity uses the normal search.
            if (!checkRefreshOnCard && rank.AlignedSFromCapture(capture, first))
            {
                PrepareTop(RegionalFeedbackArea.Right, 348);
                var feedback = ReadBoardFeedback();
                if (feedback is JoinFeedback.None or JoinFeedback.RoomFull && (RecheckBoardTitle(reverse) || HasBoardTitle(reverse)))
                {
                    var board = ReadBoardFilters(frame, capture, rgba: true, bottomUp: true);
                    if (board.ShowsOnlyS(reverse) &&
                        Match(reverse ? "join" : "bounty-daily/join-daily", JoinStrip(first, reverse), skipPreview: true) is { } join)
                        return board with { JoinS = join, Feedback = feedback };
                }
            }
            // The lower row of cards ends at y=550. Color checks above use the full capture.
            PrepareTop(FrameLoop.Width, 550);
            return ReadPreparedBountyBoard(frame, capture, rank, reverse, rgba: true, bottomUp: true,
                checkRefreshOnCard: checkRefreshOnCard);

            void PrepareTop(int width, int height)
            {
                using var top = new Mat(capture, new Rect(0, capture.Rows - height, width, height));
                matcher.Prepare(top, bottomUp: true);
            }
        }
    }

    internal BountyBoard? ReadPreparedBountyBoard(FrameStamp frame, Mat colors, IBountyRankMatcher rank,
        bool reverse, bool rgba, bool bottomUp = false, bool checkRefreshOnCard = true)
    {
        if (!HasBoardTitle(reverse)) return null;
        var board = ReadBoardFilters(frame, colors, rgba, bottomUp) with { Feedback = ReadBoardFeedback() };
        if (board.Feedback is not (JoinFeedback.None or JoinFeedback.RoomFull) || !board.ShowsOnlyS(reverse))
            return board with { Refresh = Match("refresh") };
        var badges = BoardBadges;
        for (int i = 0; i < badges.Length; i++)
        {
            var badge = badges[i];
            if (!rank.IsS(gray, badge, i)) continue;
            Rect card = new(badge.X + 5, badge.Y + 13, 360, 176);
            // Search the sliding button's strip first. Older card variants
            // and clipped lower rows still use the full verified card.
            Rect button = JoinStrip(badge, reverse);
            ScreenPoint? join = reverse ? Match("join", button) ?? Match("join", card) :
                Match("bounty-daily/join-daily", button) ?? Match("bounty-daily/join-daily", card) ?? Match("join", card);
            if (reverse && join is null && Match("join-bottom", card) is { } bottom)
                join = bottom with { Y = bottom.Y - 16 };
            if (join is not null)
                return board with { JoinS = join, Refresh = checkRefreshOnCard ? Match("refresh") : null };
        }
        return board with { Refresh = Match("refresh") };
    }

    private static Rect JoinStrip(ScreenPoint badge, bool reverse) => reverse ?
        new(badge.X + 254, badge.Y + 82, 94, 80) : new(badge.X + 273, badge.Y + 102, 58, 40);

    private bool RecheckBoardTitle(bool reverse)
    {
        string name = reverse ? "board-title" : "bounty-daily/order-title";
        var title = templates[name];
        if (title.LastReader != matcher || title.LastResult is not { } point) return false;

        // Only reuse the location. Match the title at full precision on the new card frame.
        int width = title.Image.Width, height = title.Image.Height;
        Rect bounds = new(point.X - width / 2, point.Y - height / 2, width, height);
        return (bounds & title.Search) == bounds && Match(name, bounds, skipPreview: true) is not null;
    }

    private bool HasBoardTitle(bool reverse) => reverse ? Match("board-title") is not null :
        BountyMatches("order-title") || BountyMatches("order-locked-title");

    private static BountyBoard ReadBoardFilters(FrameStamp frame, Mat colors, bool rgba, bool bottomUp)
    {
        return new(frame, Filter(766), Filter(876), Filter(978), null, null, JoinFeedback.None);

        GradeFilter Filter(int x)
        {
            using var box = new Mat(colors, new Rect(x - 3, bottomUp ? colors.Rows - 175 : 168, 7, 7));
            var color = Cv2.Mean(box);
            double r = rgba ? color.Val0 : color.Val2, g = color.Val1, b = rgba ? color.Val2 : color.Val0;
            if (r is >= 45 and <= 135 && g <= 90 && b <= 50 && r >= g + 25)
                return GradeFilter.On;
            if (r >= 180 && g >= 140 && b >= 95)
                return GradeFilter.Off;
            return GradeFilter.Unconfirmed;
        }
    }

    private JoinFeedback ReadBoardFeedback()
    {
        if (!MayHaveBoardNotice(gray)) return JoinFeedback.None;
        var feedback = ReadJoinFeedback(gray, default);
        if (feedback != JoinFeedback.None) return feedback;
        foreach (var (name, _) in BountyFullNotices)
            if (Match(name, skipPreview: true) is not null) return JoinFeedback.RoomFull;
        return HasRegionalNotice(gray, default) ? JoinFeedback.Unavailable : JoinFeedback.None;
    }

    // All join notices have a dark background behind their centered text.
    // On the usual unobstructed parchment, skip the multi-scale toast searches.
    private static unsafe bool MayHaveBoardNotice(Mat gray)
    {
        byte* first = (byte*)gray.Data;
        long stride = gray.Step();
        for (int y = 220; y < 336; y += 3)
        {
            byte* row = first + y * stride;
            int dark = 0;
            for (int x = 535; x < 805; x += 4)
                if (row[x] < 135 && ++dark >= 6) return true;
        }
        return false;
    }

    internal JoinFeedback ReadRegionalJoinFeedback(Mat capture, bool includeBountyFeedback = true, bool bottomUp = false)
    {
        Rect search = includeBountyFeedback ? RegionalFeedbackArea : templates[RegionalRoomFailed].Search;
        Rect captured = bottomUp ? new(search.X, capture.Rows - search.Bottom, search.Width, search.Height) : search;
        Mat previous = regionalFeedbackPrevious!, localGray = regionalFeedbackGray!;
        // A first-card scan does not inspect the bounty notices, even if its image matches the next frame.
        if (regionalFeedbackBottomUp == bottomUp && regionalFeedbackIncludesBounty == includeBountyFeedback &&
            SameFeedbackPixels(capture, captured, previous))
            return regionalFeedbackResult;

        using var crop = new Mat(capture, captured);
        if (bottomUp)
        {
            Cv2.Flip(crop, regionalFeedbackUpright!, FlipMode.X);
            Cv2.CvtColor(regionalFeedbackUpright!, localGray, ColorConversionCodes.RGBA2GRAY);
        }
        else Cv2.CvtColor(crop, localGray, ColorConversionCodes.RGBA2GRAY);
        Point origin = search.Location;
        JoinFeedback feedback = HasJoinFeedback(RegionalRoomFailed, localGray, origin) ? JoinFeedback.RoomFailed :
            HasJoinFeedback(RegionalRoomFull, localGray, origin) ? JoinFeedback.RoomFull :
            includeBountyFeedback ? ReadJoinFeedback(localGray, origin) : JoinFeedback.None;
        if (feedback == JoinFeedback.None && HasRegionalNotice(localGray, origin))
            feedback = HasJoinFeedback("regional-full-small", localGray, origin) ||
                HasJoinFeedback("regional-full-large", localGray, origin)
                ? JoinFeedback.RoomFull : JoinFeedback.Unavailable;
        crop.CopyTo(previous);
        regionalFeedbackBottomUp = bottomUp;
        regionalFeedbackIncludesBounty = includeBountyFeedback;
        return regionalFeedbackResult = feedback;
    }

    private static unsafe bool HasRegionalNotice(Mat gray, Point origin)
    {
        // A centered toast has two dark margins spanning the chat and bright text between them.
        // Ignore the very small, unreadable first/last animation frames.
        byte* start = (byte*)gray.Data + 500 - origin.X;
        long stride = gray.Step();
        for (int y = 231; y <= 251; y += 2)
        {
            byte* top = start + (y - origin.Y) * stride;
            byte* bottom = top + 36 * stride;
            int dark = 0;
            for (int x = 0; x < 280; x += 5)
                if (top[x] < 100 && bottom[x] < 100) dark++;
            if (dark < 50) continue;
            int text = 0;
            for (int dy = 5; dy < 34; dy += 3)
            {
                byte* row = top + dy * stride;
                for (int x = 60; x < 220; x += 3)
                    if (row[x] > 155 && ++text >= 30) return true;
            }
        }
        return false;
    }

    private static unsafe bool SameFeedbackPixels(Mat capture, Rect area, Mat previous)
    {
        if (previous.Empty()) return false;
        long stride = capture.Step(), priorStride = previous.Step();
        int width = area.Width * 4;
        byte* current = (byte*)capture.Data + area.Y * stride + area.X * 4, prior = (byte*)previous.Data;
        for (int y = 0; y < area.Height; y++)
            if (!new ReadOnlySpan<byte>(current + y * stride, width).SequenceEqual(new ReadOnlySpan<byte>(prior + y * priorStride, width)))
                return false;
        return true;
    }

    private JoinFeedback ReadJoinFeedback(Mat source, Point origin)
    {
        if (HasJoinFeedback("bounty-daily/order-join-success", source, origin) ||
            HasJoinFeedback("order-join-success-early", source, origin) ||
            HasJoinFeedback("order-join-success-large", source, origin))
            return JoinFeedback.Joined;
        if (HasJoinFeedback("join-disbanded", source, origin) || HasJoinFeedback("join-closed", source, origin) ||
            HasJoinFeedback("battle-word", source, origin) || HasJoinFeedback("order-join-started-tail", source, origin))
            return JoinFeedback.Unavailable;
        for (int i = 0; i < 6; i++)
            if (HasJoinFeedback($"order-join-started-{i}", source, origin))
                return JoinFeedback.Unavailable;
        return JoinFeedback.None;
    }

    private bool HasJoinFeedback(string name, Mat source, Point origin)
    {
        // On a board the toast often persists for many frames. ScreenMatcher
        // reuses hits and misses only after comparing the entire current crop.
        // Regional chat supplies its own translated crop and cache.
        if (ReferenceEquals(source, gray) && origin == default)
            return Match(name, skipPreview: true) is not null;
        ScreenTemplate template = templates[name];
        Rect area = template.Search;
        area.X -= origin.X;
        area.Y -= origin.Y;
        return matcher.MatchOriginal(source, template, area) is not null;
    }

    public IntelligenceScreen ReadIntelligence(FrameStamp frame, Mat upright, IntelligencePortraits portraits, bool rgba)
    {
        matcher.Prepare(upright, rgba);
        if (lastIntelligence.Phase == IntelligencePhase.Placement &&
            !intelligenceEvidence.Empty() && SamePlacement(upright))
            return lastIntelligence with { Frame = frame };
        lastIntelligence = default;
        if (ReadIntelligenceScore(frame)?.ConfirmResult is { } confirm)
            return new(frame, IntelligencePhase.Score, Confirm: confirm);
        if (Battle("matching"))
            return new(frame, IntelligencePhase.Matching);
        if (Battle("round-suffix"))
        {
            int? round = null;
            for (int i = 1; i <= 5; i++)
            {
                if (!Battle($"round-{i}"))
                    continue;
                if (round is not null)
                    return new(frame, IntelligencePhase.Unconfirmed);
                round = i;
            }
            if (Battle("combat-corner"))
                return new(frame, IntelligencePhase.Combat, round);
            if (Battle("shop-title"))
            {
                if (!Battle("ready"))
                    return new(frame, IntelligencePhase.Prepared, round);
                var matches = portraits.MatchBoardAndShop(frame, upright, rgba);
                var board = new IntelligenceSlot[9];
                var shop = new IntelligenceSlot[5];
                for (int i = 0; i < board.Length; i++)
                {
                    if (matches[i] is { Score: >= .88f, Margin: >= .15f } known)
                    {
                        board[i] = new(CardSlotState.Known, known.Card);
                        continue;
                    }
                    Rect cell = IntelligencePortraits.Slots[i];
                    var center = new ScreenPoint(cell.X + 73, cell.Y + 94);
                    Rect background = new(center.X - 55, center.Y - 55, 110, 110);
                    Rect plus = new(center.X - 23, center.Y - 24, 47, 49);
                    bool open = Battle("empty-board", background) ||
                        Battle("empty-board-dark-variant", background) ||
                        Battle("empty-board-selected-variant", background) || Battle("selected-board", background);
                    for (int j = 0; !open && j < 9; j++)
                        open = Battle($"empty-board-{j}", background) || Battle($"selected-board-{j}", background);
                    board[i] = open || EmptyCardBack("board", background)
                        ? new(CardSlotState.Empty, Place: Battle("plus", plus) || Battle("plus-variant", plus) ? center : null)
                        : portraits.Classify(i, upright, rgba, selected: false);
                }
                List<int> selected = [];
                bool selecting = board.Any(cell => cell.Place is not null);
                for (int i = 0; i < shop.Length; i++)
                {
                    Rect card = IntelligencePortraits.Slots[i + 9];
                    Rect background = new(card.X + 25, card.Y + 40, card.Width - 45, card.Height - 80);
                    bool highlighted = selecting && GreenEdge(card);
                    if (highlighted)
                        selected.Add(i);
                    if (matches[i + 9] is { Score: >= .88f, Margin: >= .15f } known)
                    {
                        shop[i] = new(CardSlotState.Known, known.Card);
                        continue;
                    }
                    shop[i] = Battle("empty-shop", background) || Battle("empty-shop-blue-variant", background) ||
                        Battle("empty-shop-dark-variant", background) || EmptyCardBack("shop", background) ? new(CardSlotState.Empty) :
                        portraits.Classify(i + 9, upright, rgba, highlighted);
                }
                lastIntelligence = new(frame, IntelligencePhase.Placement, round, board, shop, selected.Count == 1 ? selected[0] : null,
                    Ready: new(1118, 654), Refresh: Battle("refresh-one") ? new(1115, 535) : null);
                upright.CopyTo(intelligenceEvidence);
                return lastIntelligence;
            }
        }
        if (Match("intelligence-tasks/reward-title") is not null &&
            (Match("intelligence-tasks/reward-medal") is not null || Match("intelligence-tasks/reward-medal-daily") is not null) &&
            Match("intelligence-tasks/reward-confirm") is not null)
            return new(frame, IntelligencePhase.DailyReward, Confirm: new(640, 644));
        if (Match("intelligence/daily-title") is { } daily && Match("intelligence/achievement-title") is { } achievement &&
            achievement.Y > daily.Y)
            return new(frame, IntelligencePhase.DailyTasks);
        if (Match("intelligence/home-title") is not null && Match("intelligence/start") is { } start)
            return new(frame, IntelligencePhase.Lobby, Start: start);
        return new(frame, IntelligencePhase.Unconfirmed);

        bool Battle(string label, Rect? area = null) => Match("intelligence-battle/" + label, area) is not null;

        bool EmptyCardBack(string kind, Rect region)
        {
            using var crop = new Mat(gray, region);
            using var edges = new Mat();
            using var outline = new Mat();
            Cv2.Canny(crop, edges, 15, 50);
            foreach (var (key, template) in templates)
            {
                if (!key.StartsWith("intelligence-battle/empty-" + kind, StringComparison.Ordinal) ||
                    key.EndsWith("-variant", StringComparison.Ordinal))
                    continue;
                Cv2.MatchTemplate(crop, template.Image, this.matches, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(this.matches, out _, out double likeness, out _, out _);
                if (likeness < .60)
                    continue;
                Cv2.Canny(template.Image, outline, 15, 50);
                Cv2.MatchTemplate(edges, outline, this.matches, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(this.matches, out _, out double shape, out _, out _);
                if (shape >= .65)
                    return true;
            }
            return false;
        }

        bool SamePlacement(Mat image)
        {
            if (!Same(new(480, 10, 280, 192)) || !Same(new(588, 512, 106, 60)) ||
                !Same(new(1038, 560, 168, 123)))
                return false;
            foreach (Rect slot in IntelligencePortraits.Slots)
                if (!Same(new(slot.X, slot.Y, slot.Width + 3, slot.Height)))
                    return false;
            return true;

            bool Same(Rect region)
            {
                using var old = new Mat(intelligenceEvidence, region);
                using var now = new Mat(image, region);
                return Cv2.Norm(old, now, NormTypes.L1) == 0;
            }
        }

        unsafe bool GreenEdge(Rect card)
        {
            int count = 0;
            for (int y = card.Y + 8; y < card.Bottom; y++)
            {
                byte* row = (byte*)upright.Ptr(y);
                for (int x = card.Right - 6; x < card.Right + 3; x++)
                {
                    byte* pixel = row + x * (rgba ? 4 : 3);
                    int red = pixel[rgba ? 0 : 2], green = pixel[1], blue = pixel[rgba ? 2 : 0];
                    if (green > 150 && green - red > 35 && green - blue > 15)
                        count++;
                }
            }
            return count > .18 * 9 * (card.Height - 8);
        }
    }

    public unsafe GameScreen ReadMuMu(FrameStamp frame, ReadOnlySpan<byte> pixels, Mat upright)
    {
        CopyUpright(pixels, upright);
        return ReadUpright(frame, upright);
    }

    public static unsafe void CopyUpright(ReadOnlySpan<byte> pixels, Mat upright)
    {
        fixed (byte* address = pixels)
        {
            using var bottomUp = Mat.FromPixelData(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4,
                (nint)address);
            Cv2.Flip(bottomUp, upright, FlipMode.X);
        }
    }

    public GameScreen ReadUpright(FrameStamp frame, Mat upright) => ReadUpright(frame, upright, out _);

    // Borrowed read-only for this frame; do not retain it across reader calls.
    internal GameScreen ReadUpright(FrameStamp frame, Mat upright, out Mat? frameGray)
    {
        frameGray = null;
        if (PresetSwitch.IsVisible(upright, rgba: true))
            return new(frame, GameScene.DefaultPreset);
        frameGray = PrepareUprightGray(upright);
        return ReadBattleObjects(ReadGray(frame, upright, rgba: true), upright, rgba: true);
    }

    internal Mat PrepareUprightGray(Mat upright) => matcher.Prepare(upright);

    internal GameScreen ReadPreparedUpright(FrameStamp frame, Mat upright) =>
        PresetSwitch.IsVisible(upright, rgba: true) ? new(frame, GameScene.DefaultPreset) :
        ReadBattleObjects(ReadGray(frame, upright, rgba: true), upright, rgba: true);

    public bool ReadHall(Mat upright)
    {
        PrepareUprightGray(upright);
        return IsHall();
    }

    private GameScreen ReadBattleObjects(GameScreen screen, Mat pixels, bool rgba)
    {
        if (player is null && attacks is null)
            return screen;
        bool boss = guidance is not null &&
            (Match("hayabusa-name") is not null && Match("hayabusa-portrait") is not null ||
             Match("hayabusa-shadow-name") is not null && Match("hayabusa-shadow-portrait") is not null);
        if (boss || !bossOnly && screen.Is(GameScene.Battle))
        {
            var identified = screen with
            {
                Scene = GameScene.Battle,
                Player = player?.Locate(screen.Frame, pixels, rgba),
                Attacks = attacks?.Detect(screen.Frame, pixels, rgba).ToArray()
            };
            bool rightUp = boss && Match("hayabusa-right-up") is not null;
            HayabusaDodgeControls? controls = boss && Match("hayabusa-down") is not null && (rightUp ||
                Match("hayabusa-right-jump") is not null || Match("hayabusa-right-jump-live") is not null)
                ? new(rightUp) : null;
            var advice = boss ? guidance?.Evaluate(identified, pixels, rgba, controls.HasValue,
                controls.HasValue ? Match("weapon-ready") : null, rightUp, reserveWeapons: ReserveHayabusaWeapons,
                learnedPolicyGray: LearnedHayabusaDodge ? gray : null) : null;
            return identified with
            {
                Advice = advice, Formation = boss ? guidance?.Formation : null, DodgeControls = controls,
                RopeHeight = boss ? guidance?.RopeHeight(screen.Frame) : null,
                PlayerPosition = boss ? guidance?.PlayerPosition : null,
                PlayerVerticalVelocity = boss ? guidance?.PlayerVerticalVelocity : null,
                FlashResponse = boss ? guidance?.FlashResponse : null
            };
        }
        // Leaving combat for character selection also invalidates the old player's visual track.
        player?.Reset();
        attacks?.Reset();
        guidance?.Reset();
        return screen;
    }

    private GameScreen ReadGray(FrameStamp frame, Mat pixels, bool rgba)
    {
        if (gray.Width != FrameLoop.Width || gray.Height != FrameLoop.Height)
            throw new InvalidOperationException("界面识别需要 1280×720 画面。");
        if (monthly || freeAttempts)
        {
            if (ReadReward(frame) is { } reward)
                return reward;
            if (limited && TenDaySignInPage.Matches(this, pixels, rgba))
                return new(frame, GameScene.TenDaySignIn, Back: TenDaySignInPage.Close);
            if (ReadSignInOrHouse(frame) is { } dailyMenu)
                return dailyMenu;
        }
        if (petPatrol && ReadPetPage(frame) is not null)
            return new(frame, GameScene.PetPatrol); // The active patrol must not use the navigator's exit action.
        if (freeAttempts && ReadFreeAttempts(frame, pixels, rgba) is { } daily)
            return daily;
        if (Match("training-title") is not null && Match("training-parameters") is not null)
            return new(frame, GameScene.TrainingSetup);
        if (navigation)
        {
            if (Match("startup-network") is not null)
                return new(frame, GameScene.NetworkError);
            if (LoginPage.Read(frame, this) is { } login)
                return new(frame, GameScene.Login, Entry: login.LoginButton);
            if (Match("result-title") is not null && Match("result-confirm") is { } result)
                return new(frame, GameScene.Settlement, ConfirmResult: result);
            if (Match("board-title") is not null)
                return new(frame, GameScene.BountyBoard, Refresh: Match("refresh"));
            if (Match("startup-hall-title") is not null && Match("startup-hall-bounty") is not null)
                return new(frame, GameScene.Hall);
        }
        if (Match("startup-home") is not null || navigation && !freeAttempts &&
            Match("intelligence/navigation-home") is not null &&
            (Match("intelligence/navigation-home-summon") ?? Match("daily-cleanup/home")) is not null)
            return new(frame, GameScene.Home, OpenMonthlySignIn: monthly ? FindHomeMonthly() : null,
                OpenFriends: friends ? FindHomeFriends() : null);
        ScreenPoint? slide = Match("battle-slide") ?? Match("battle-down");
        ScreenPoint? jump = Match("battle-jump");
        if (slide is not null && jump is not null)
            return new(frame, GameScene.Battle, Jump: jump, Slide: slide);
        if (navigation && ReadTeamRoomFooter(frame) is { } room)
            return room;
        return new(frame, GameScene.Unknown);
    }

    // These fixed daily pages share the same catalogue used by their own activity readers.
    // Navigation calls it on the already prepared gray frame before searching other activities.
    internal GameScreen? ReadDailyMenuExit(FrameStamp frame) =>
        ReadSignInOrHouse(frame) ?? ReadRankMenu(frame) ?? ReadFixedActivityExit(frame);

    internal GameScreen? ReadFixedActivityExit(FrameStamp frame) =>
        FixedExit(frame, GameScene.AbyssAdventure, "daily-cleanup/nav-abyss-title", "daily-cleanup/nav-abyss-back") ??
        ReadPetPage(frame) ??
        FixedExit(frame, GameScene.LandladyQuiz, "daily-cleanup/nav-quiz-title", "daily-cleanup/nav-quiz-back");

    private GameScreen? ReadPetPage(FrameStamp frame) =>
        FixedExit(frame, GameScene.PetPatrol, "daily-cleanup/nav-pet-title", "daily-cleanup/nav-pet-back");

    private GameScreen? FixedExit(FrameStamp frame, GameScene scene, string title, string arrow)
    {
        // The shared arrow is not enough to identify a page; both controls must be visible now.
        return templates.ContainsKey(title) && templates.ContainsKey(arrow) &&
            Match(title) is not null && Match(arrow) is { } back
            ? new(frame, scene, Back: back) : null;
    }

    private GameScreen? ReadSignInOrHouse(FrameStamp frame)
    {
        if (Match("daily-cleanup/monthly-sidebar") is not null)
            return new(frame, GameScene.MonthlySignIn, SignInSidebar: true, Back: new(1238, 48));
        if (Match("daily-cleanup/monthly") is not null)
            return new(frame, GameScene.MonthlySignIn, Back: new(1200, 710));
        if (templates.ContainsKey("daily-cleanup/house-rice-shortage") && ReadHouseOverlay(frame) is { } overlay)
            return overlay;
        if (Match("house-catalog") is not null && Match("house-shop") is not null)
            return new(frame, GameScene.House, Back: new(65, 50),
                Entry: house && Match("daily-cleanup/house-idle") is not null ? new(320, 650) : null,
                ClaimTraining: house && Match("daily-cleanup/house-complete") is not null ? new(320, 650) : null);
        return null;
    }

    private GameScreen? ReadHouseOverlay(FrameStamp frame)
    {
        // A purchase prompt and the five-rice training prompt share the same buttons.
        // Navigation may only cancel. The activity must also verify the selected portrait before paying.
        if (gray.At<byte>(324, 424) < 25 && Match("daily-cleanup/house-cancel") is { } cancel &&
            Match("daily-cleanup/house-confirm") is { } confirm && HouseBehindOverlay())
        {
            if (Match("daily-cleanup/house-rice-shortage") is not null)
                return new(frame, GameScene.HouseRiceShortage, Back: cancel);
            if (Match("daily-cleanup/house-fee") is not null && Match("house-five") is not null)
                return new(frame, GameScene.HouseTrainingFee, Back: cancel, ConfirmResult: confirm);
        }
        if (Match("daily-cleanup/house-picker") is not null && Match("daily-cleanup/house-start") is { } start &&
            HouseBehindOverlay())
            return new(frame, GameScene.HousePicker, Back: new(1014, 397), Entry: start);
        return null;

        bool HouseBehindOverlay() => Match("house-catalog", dimmed: true) is not null &&
            Match("house-shop", dimmed: true) is not null;
    }

    // Rank rewards only need the reward popup and the two rank pages on the
    // hot path; keep the general reader as a fallback for entering and recovery.
    internal GameScreen ReadRankRewards(FrameStamp frame, Mat upright)
    {
        if (PresetSwitch.IsVisible(upright, rgba: true))
            return new(frame, GameScene.DefaultPreset);
        PrepareUprightGray(upright);
        return ReadReward(frame) ?? ReadRankMenu(frame) ?? ReadGray(frame, upright, rgba: true);
    }

    private GameScreen? ReadRankMenu(FrameStamp frame)
    {
        if (IsCurrentRankPreview() || Match("daily-cleanup/rank-preview") is not null)
            return new(frame, GameScene.RankPreview, Back: new(75, 50));
        if (Match("daily-cleanup/rank") is not null)
            return new(frame, GameScene.RankTasks, Back: new(75, 50));
        return null;
    }

    internal bool IsCurrentRankPreview() =>
        RankAsset("rank-current-preview-corner") is not null && Match("daily-cleanup/rank") is not null;

    internal bool IsCurrentRankPreviewExpanded() => RankAsset("rank-current-preview-paper") is not null;
    internal ScreenPoint? RankPreviewNext() => RankAsset("rank-preview-next");

    private ScreenPoint? RankAsset(string name)
    {
        string asset = "daily-cleanup/" + name;
        return templates.ContainsKey(asset) ? Match(asset) : null;
    }

    private GameScreen? ReadFreeAttempts(FrameStamp frame, Mat pixels, bool rgba)
    {
        if (shops && ReadShopPurchase(frame, pixels, rgba) is { } checkout)
            return checkout;
        if (Match("daily-cleanup/friend-guide") is not null)
            return new(frame, GameScene.Guide, Entry: new(640, 331));
        if (Match("daily-cleanup/friend-rice-title") is not null)
            return new(frame, GameScene.RiceInbox, Back: new(640, 700));
        if (Match("daily-cleanup/friend-list") is not null &&
            Match("daily-cleanup/friend-inbox-entry") is not null)
            return new(frame, GameScene.Friends, Entry: new(1217, 49), Back: new(55, 46));
        if (ReadRankMenu(frame) is { } rank)
            return rank;
        if (Match("daily-cleanup/trial") is not null)
            return new(frame, GameScene.VillageTrial, Back: new(58, 53));
        if (Match("daily-cleanup/hall") is not null)
            return new(frame, GameScene.Hall, Back: new(78, 53));
        if (shops && (Match("limited-shop-guide") ?? Match("daily-cleanup/shop-guide") ??
            Match("daily-cleanup/shop-stone-guide")) is not null)
            return new(frame, GameScene.Guide, Entry: new(640, 100));
        if (Match("daily-cleanup/bounty-tab") is not null)
            return new(frame, GameScene.BountyShop, Back: new(75, 45));
        if (Match("daily-cleanup/limited-shop") is not null)
            return new(frame, GameScene.LimitedShop, Back: new(75, 45));
        if (Match("daily-cleanup/daily-shop") is not null)
            return new(frame, GameScene.DailyShop, Back: new(75, 45));
        if (Match("daily-cleanup/shop") is not null)
            return new(frame, GameScene.Shop, Back: new(75, 45));
        if (Match("daily-cleanup/summon-guide") is not null)
            return new(frame, GameScene.Guide, Entry: new(640, 100));
        if (ReadFamilyPrayer(frame) is { } prayer)
            return prayer;
        if (Match("daily-cleanup/curse") is not null)
            return new(frame, GameScene.CurseRefinement, Back: new(78, 52),
                FreeAttempt: Match("daily-cleanup/curse-free") is null ? null : new(430, 625));
        if (Match("daily-cleanup/weapon") is not null)
            return new(frame, GameScene.SilverVault, Back: new(40, 48),
                FreeAttempt: Match("daily-cleanup/weapon-free") is null ? null : new(780, 650));
        if (Match("daily-cleanup/vault") is not null)
            return new(frame, GameScene.GoldVault, Back: new(40, 48), Entry: new(1215, 365));
        if (Match("daily-cleanup/summon") is not null)
            return new(frame, GameScene.Summon, Back: new(40, 48), Entry: Match("daily-cleanup/weapon-entry"),
                LimitedSignIn: limited ? FindLimitedEntry() : null);
        if (ReadFamilyCourtyard(frame, pixels, rgba) is { } courtyard)
            return courtyard;
        if (Match("intelligence/navigation-home") is not null &&
            (Match("intelligence/navigation-home-summon") ?? Match("daily-cleanup/home")) is { } summon)
            return new(frame, GameScene.Home, OpenMonthlySignIn: monthly ? FindHomeMonthly() : null, Entry: summon,
                LimitedSignIn: null,
                OpenFriends: friends ? FindHomeFriends() : null);
        return null;
    }

    public GameScreen? ReadFamilyPrayer(FrameStamp frame) => Match("daily-cleanup/prayer") is null ? null :
        new(frame, GameScene.FamilyPrayer, Back: new(50, 55), FreeAttempt:
            (Match("daily-cleanup/blessing-free") ?? Match("blessing-expanded")) is not null ? new(310, 651) : null);

    public GameScreen? ReadFamilyCourtyard(FrameStamp frame, Mat pixels, bool rgba)
    {
        bool welcome = FamilyWelcomeVisible(pixels, rgba);
        if ((!welcome && !IsFamilyHall()) ||
            Match("daily-cleanup/family-welcome-members", threshold: welcome ? .90 : null) is null)
            return null;
        if (welcome)
            return new(frame, GameScene.Guide, Entry: new(640, 650));
        ScreenPoint? prayer = Match("daily-cleanup/family") is { } rim ? new(rim.X + 12, rim.Y - 2) : null;
        return new(frame, GameScene.FamilyHall, Back: new(90, 65), Entry: prayer);
    }

    private static unsafe bool FamilyWelcomeVisible(Mat pixels, bool rgba)
    {
        int channels = pixels.Channels(), red = rgba ? 0 : 2, blue = rgba ? 2 : 0;
        const int required = 980 * 220 * 9 / 10;
        int dark = 0;
        for (int y = 260; y < 480; y++)
        {
            byte* p = (byte*)pixels.Ptr(y) + 150 * channels;
            for (int x = 150; x < 1130; x++, p += channels)
                if (Math.Max(Math.Max(p[0], p[1]), p[2]) < 25) dark++;
            if (dark + (479 - y) * 980 < required) return false;
        }
        return GoldLine(210) && GoldLine(505);

        bool GoldLine(int top)
        {
            int count = 0;
            for (int y = top; y < top + 20; y++)
            {
                byte* p = (byte*)pixels.Ptr(y) + 100 * channels;
                for (int x = 100; x < 1180; x++, p += channels)
                    if (p[red] > 140 && p[1] > 90 && p[red] > p[blue] + 30) count++;
            }
            return count >= .25 * 1080 * 20;
        }
    }

    private unsafe bool IsFamilyHall()
    {
        int white = 0, dark = 0;
        for (int y = 39; y < 91; y++)
        {
            byte* row = (byte*)gray.Ptr(y);
            for (int x = 60; x < 119; x++)
            {
                if (row[x] > 215) white++;
                if (row[x] < 80) dark++;
            }
        }
        const int count = 52 * 59;
        return white > count * .20 && dark > count * .40;
    }

    internal (WarmSnowDailyPage Page, WarmSnowBattleControls? Controls, WarmSnowRunPage Run) ReadWarmSnowFrame(
        Mat upright, int? relics, int? kills, bool preserveEmptyGear, bool preferCombat, bool explore = false, bool skipRoomRelic = false, bool skipBlankPortal = false, bool? difficultyVerified = null)
    {
        PrepareUprightGray(upright);
        if (preferCombat && WarmSnowBattleControls.Read(this, upright) is { } battle) return (default, battle, default);
        var page = WarmSnowDailyPage.Read(this, upright);
        if (page.Panel != WarmSnowPanel.Unknown) return (page, null, default);
        if (!preferCombat && WarmSnowBattleControls.Read(this, upright) is { } opened) return (default, opened, default);
        return (default, null, WarmSnowRunPage.Read(this, upright, relics, kills, preserveEmptyGear, explore, skipRoomRelic, skipBlankPortal, difficultyVerified));
    }

    internal (WarmSnowMultiScreen, WarmSnowBattleControls?) ReadWarmSnowMultiplayer(Mat upright,
        bool mayChooseBook = false, bool readFinalBoss = true, bool confirmedFinalBoss = false)
    {
        PrepareUprightGray(upright);
        return WarmSnowMultiplayer.Read(this, upright, mayChooseBook, readFinalBoss, confirmedFinalBoss);
    }

    internal bool IsWarmSnowGear()
    {
        loadWarmSnowGear?.Invoke();
        loadWarmSnowGear = null;
        return MatchOptional("warm-snow/gear-close") is not null && MatchWarmSnowGearMenu() is not null;
    }

    internal ScreenPoint? MatchWarmSnowGearMenu(bool explore = false)
    {
        // The portrait shows through the menu. A weaker menu needs a relic control.
        // After equipping, the transfer button is gone and the page label is dimmed.
        const string menu = "warm-snow/gear-menu", page = "warm-snow/gear-page";
        return Match(menu) ?? (explore || Match(page) is not null || Match("warm-snow/gear-pick") is not null ||
            Match("warm-snow/gear-replace") is not null ||
            Match(page, threshold: .86) is not null && Match("warm-snow/gear-empty") is not null
            ? Match(menu, threshold: .86) : null);
    }

    internal WarmSnowRunPage ReadWarmSnowRun(Mat upright, int? relics, int? kills, bool preserveEmptyGear, bool explore = false, bool? difficultyVerified = null)
    {
        PrepareUprightGray(upright);
        return WarmSnowRunPage.Read(this, upright, relics, kills, preserveEmptyGear, explore, difficultyVerified: difficultyVerified);
    }

    internal WarmSnowBattleControls? ReadWarmSnowBattle(Mat upright)
    {
        PrepareUprightGray(upright);
        return WarmSnowBattleControls.Read(this, upright);
    }

    internal WarmSnowDailyPage ReadWarmSnowDaily(Mat upright)
    {
        PrepareUprightGray(upright);
        return WarmSnowDailyPage.Read(this, upright);
    }

    private ScreenPoint? FindLimitedEntry()
    {
        if (Match("daily-cleanup/winter-signin-entry") is not { } label ||
            Match("limited-entry-scroll") is not { } scroll ||
            Math.Abs(label.X - scroll.X - 3) > 3 || Math.Abs(label.Y - scroll.Y - 32) > 3)
            return null;
        return new(label.X, label.Y - 20);
    }

    private static readonly (string Suffix, double Scale)[] FestivalSizes =
        [("", 1), ("-98", .98), ("-102", 1.02), ("-96", .96), ("-104", 1.04)];

    // MuMu supplies bottom-up RGBA. Avoid flipping combat frames just to look for the white X.
    internal static unsafe bool MayShowFestivalGift(Mat raw)
    {
        int white = 0;
        for (int y = 70; y < 182; y += 6)
        {
            var row = (Vec4b*)raw.Ptr(FrameLoop.Height - y - 1);
            for (int x = 1090; x < 1240; x += 6)
                if (row[x].Item0 > 218 && row[x].Item1 > 218 && row[x].Item2 > 218 && ++white >= 12)
                    return true;
        }
        return false;
    }

    internal GameScreen? ReadFestivalGift(FrameStamp frame, Mat upright)
    {
        if (!templates.ContainsKey("daily-cleanup/festival-close")) return null;
        PrepareUprightGray(upright);
        if (Match("daily-cleanup/festival-close") is not { } close) return null;
        // The lower button has the same gold border and costs money. Require the whole
        // 免费领取 label and both gold shoulders in the free row, independent of the artwork.
        foreach (var (suffix, scale) in FestivalSizes)
        {
            int shoulder = (int)Math.Round(54 * scale);
            if (Match("festival-free" + suffix) is { } free &&
                Gold(upright.At<Vec4b>(free.Y, free.X - shoulder)) && Gold(upright.At<Vec4b>(free.Y, free.X + shoulder)))
                return new(frame, GameScene.FestivalGift, Entry: free, Back: close);
            if (Match("festival-sold" + suffix) is not null)
                return new(frame, GameScene.FestivalGift, Back: close);
        }
        return null;

        static bool Gold(Vec4b p) => p.Item0 >= 225 && p.Item1 >= 175 && p.Item2 <= 120;
    }

    internal ScreenPoint? ReadFestivalReward(Mat upright)
    {
        PrepareUprightGray(upright);
        return Match("limited-reward-banner") is not null
            ? Match("daily-cleanup/winter-signin-reward-confirm") : null;
    }

    internal ScreenPoint? ReadWinterGift(Mat upright)
    {
        PrepareUprightGray(upright);
        return Match("limited-reward-banner") is not null &&
            Match("limited-gift-left") is { } left && Match("limited-gift-right") is { } right &&
            Math.Abs(left.Y - right.Y) <= 3 && Math.Abs(left.X + right.X - 1280) <= 12
            ? Match("daily-cleanup/winter-signin-reward-confirm") : null;
    }

    internal bool ReadWinterSignIn(Mat upright, out ScreenPoint? claim)
    {
        claim = null;
        PrepareUprightGray(upright);
        return Match("daily-cleanup/winter-signin-title") is not null &&
            TenDaySignInPage.ReadCards(this, upright, out claim);
    }

    public ScreenPoint? FindHomePetEntry(GameScreen screen) => screen.Is(GameScene.Home)
        ? FindHomeCaption(PetCaption, 29, "daily-cleanup/pet-home-label", 29) : null;
    public bool HasPetExperienceReward() => Match("daily-cleanup/pet-exp-reward") is not null;
    public ScreenPoint? FindGoldVaultCard() => Match("daily-cleanup/gold-vault-entry");
    public ScreenPoint? FindSilverVaultCard() => Match("daily-cleanup/weapon-entry");
    public ScreenPoint? FindBountyShopBookletTitle(string grade) => Match("daily-cleanup/bounty-" + grade.ToLowerInvariant() + "-title");

    public bool HasNinjaCoin(Rect area, bool large = false) => large
        ? Match("daily-cleanup/coin-buy", area) is not null
        : Match("daily-cleanup/coin-slot", area) is not null || Match("daily-cleanup/coin-bounty", area) is not null ||
          Match("daily-cleanup/coin-store", area) is not null || Match("daily-cleanup/coin-spent", area) is not null;

    private unsafe GameScreen? ReadShopPurchase(FrameStamp frame, Mat pixels, bool rgba)
    {
        if (Match("daily-cleanup/purchase-label") is not { } label ||
            !Gold(label.X - 22, label.Y - 19) || !Gold(label.X + 17, label.Y + 19))
            return null;
        // Both product dialogs use the same button. Verify its own currency to the left of 购买.
        bool coins = HasNinjaCoin(new(label.X - 203, label.Y - 27, 80, 54), large: true);
        return new(frame, GameScene.ShopPurchase, Back: new(1100, 90),
            BuyWithNinjaCoins: coins ? new(label.X - 78, label.Y) : null);

        bool Gold(int x, int y)
        {
            byte* pixel = (byte*)pixels.Ptr(y) + x * pixels.Channels();
            return pixel[rgba ? 0 : 2] >= 210 && pixel[1] >= 160 && pixel[rgba ? 2 : 0] < 140;
        }
    }

    public int? TrialFoodTemplate()
    {
        if (Match("daily-cleanup/food-4") is not null)
            return 4;
        return Match("daily-cleanup/food-9") is not null ? 9 : null;
    }

    // Previous season overlays may surface during an unrelated task or after a reconnect.
    // The trophy page has no button. Require both rules, the title, cup, rank and continue text.
    internal ScreenPoint? ArenaSettlement(Mat rgba)
    {
        double White(Rect area) => WeekendVision.Share(rgba, area, static p => WeekendVision.Minimum(p) > 198, step: 2);
        double Gold(Rect area) => WeekendVision.Share(rgba, area, static p =>
            p.Item0 > 170 && p.Item1 > 116 && p.Item0 - p.Item2 > 92, step: 2);

        if (White(new(300, 196, 700, 5)) > .84 && White(new(300, 472, 700, 4)) > .85 &&
            Gold(new(600, 223, 130, 37)) is > .17 and < .33 && Gold(new(564, 304, 115, 62)) > .13 &&
            White(new(540, 409, 250, 41)) is > .06 and < .25 &&
            White(new(536, 609, 234, 40)) is > .15 and < .28)
            return new(654, 626);

        // 成功晋级 has a moving emblem between the heading and the promotion threshold.
        if (White(new(300, 144, 700, 4)) > .85 && White(new(300, 541, 700, 4)) > .85 &&
            White(new(571, 177, 140, 43)) is > .14 and < .31 &&
            White(new(482, 491, 320, 35)) is > .10 and < .25 &&
            WeekendVision.Share(rgba, new(300, 548, 700, 38), static p =>
                p.Item2 > 148 && p.Item2 - p.Item0 > 50, step: 2) > .86 &&
            Gold(new(542, 587, 194, 58)) > .62 &&
            WeekendVision.Share(rgba, new(605, 603, 68, 34), static p =>
                p.Item0 < 130 && p.Item1 < 88 && p.Item2 < 68, step: 2) is > .31 and < .49)
            return new(640, 619);

        return Match("daily-cleanup/arena-previous-coins-title") is not null &&
            Match("daily-cleanup/arena-previous-coins-label") is not null
            ? Match("daily-cleanup/confirm", new(525, 604, 231, 78)) : null;
    }

    public ScreenPoint? DeclineTeamInvitation() =>
        Match("invite-accept") is not null && Match("invite-decline") is { } normal ? normal :
        Match("invite-accept-large") is not null ? Match("invite-decline-large") : null;
    public ScreenPoint? DeclineTeamInvitation(Mat upright)
    {
        PrepareUprightGray(upright);
        return DeclineTeamInvitation();
    }
    public bool ShowsBountySettlementOrReward() => IsBountySettlement() ||
        Match("result-title") is not null && Match("result-confirm") is not null ||
        BountyMatches("reward-blank-title") && BountyMatches("reward-blank-close") ||
        Match("daily-cleanup/reward-continue") is not null || Match("daily-cleanup/reward") is not null ||
        Match("daily-cleanup/reward-banner") is not null && Match("daily-cleanup/confirm") is not null;
    internal bool IsBountySettlement() => BountyMatches("daily-result-title") || BountyMatches("order-result-title") ||
        Match("hayabusa-defeat") is not null;
    public ScreenPoint? AcceptTeamInvitation() => Match("invite-accept") ?? Match("invite-accept-large");
    public bool IsFriendInvitation() => Match("invite-label") is not null;
    internal bool IsFamilyBossMemberInvitation() => Match("invite-family-label") is not null && !IsFriendInvitation();

    public ScreenPoint? OpenReverseBounty() => Match("menu-title") is not null ? Match("menu-reverse") : null;

    public ScreenPoint? OpenHallBounty() => Match("startup-hall-bounty");
    public ScreenPoint? FindVillageTrialCard() => Match("daily-cleanup/trial-hall-title") is { } title ? new(title.X, 400) : null;
    public LoginPage? ReadLoginPage(FrameStamp frame, Mat upright)
    {
        PrepareUprightGray(upright);
        return LoginPage.Read(frame, this);
    }
    public static unsafe bool MayShowResourceUpdate(Mat bottomUpRgba)
    {
        Vec4b* panel = (Vec4b*)bottomUpRgba.Ptr(FrameLoop.Height - 1 - 350);
        if (!DarkPanel(panel[180]) || !DarkPanel(panel[1090])) return false;
        for (int y = 455; y <= 565; y += 8)
        {
            Vec4b* row = (Vec4b*)bottomUpRgba.Ptr(FrameLoop.Height - 1 - y);
            if ((Blue(row[425]) || Blue(row[475])) && (Gold(row[750]) || Gold(row[850])))
                return true;
        }
        return false;

        static bool DarkPanel(Vec4b p) => p.Item0 < 65 && p.Item1 < 65 && p.Item2 < 75 && p.Item2 > p.Item0;
        static bool Blue(Vec4b p) => p.Item2 > p.Item0 + 65 && p.Item1 > p.Item0 + 35;
        static bool Gold(Vec4b p) => p.Item0 > 195 && p.Item1 > p.Item2 + 65;
    }

    public ScreenPoint? ReadRestartUpdate(Mat upright)
    {
        PrepareUprightGray(upright);
        return Match("startup-restart-title") is not null && Match("startup-restart-message") is not null
            ? Match("startup-restart-button") : null;
    }
    public ScreenPoint? ReadResourceUpdate(Mat upright)
    {
        PrepareUprightGray(upright);
        return Match("startup-update-title") is not null && Match("startup-update-download") is not null
            ? Match("startup-update-confirm") : null;
    }
    public bool ReadLoginHome(Mat upright, bool allowDailyVariant = false)
    {
        PrepareUprightGray(upright);
        return IsLoginHome(allowDailyVariant);
    }
    internal bool IsLoginHome(bool allowDailyVariant = false) => Match("intelligence/navigation-home") is not null &&
        (Match("intelligence/navigation-home-summon") is not null ||
            allowDailyVariant && Match("daily-cleanup/home") is not null);
    public ScreenPoint? ReadFamilyBossDecline(Mat upright)
    {
        PrepareUprightGray(upright);
        return Match("invite-family-boss-title") is not null ? DeclineTeamInvitation() : null;
    }
    internal GameScreen? ReadFamilyBossPage(FrameStamp frame, Mat? upright = null)
    {
        if (upright is not null) PrepareUprightGray(upright);
        if (Match("result-confirm") is { } confirm && Match("family-boss/victory") is not null)
            return new(frame, GameScene.Settlement, Back: confirm, ConfirmResult: confirm);
        return Match("family-boss/board-title") is not null
            ? new(frame, GameScene.FamilyBossBoard, Back: new(65, 40)) : null;
    }
    internal bool FamilyBossWeekDone() => Match("family-boss/weekly-complete") is not null;
    internal GameScreen? ReadFamilyBossRoom(FrameStamp frame, bool guest)
    {
        if (Match("family-boss/room-title") is null) return null;
        if (Match("family-boss/room-wait") is not null) return new(frame, GameScene.TeamRoom);
        return guest ? ReadTeamRoomFooter(frame) : null;
    }
    internal ScreenPoint? FamilyBossCourtyardEntry() =>
        IsFamilyHall() ? Match("family-boss/courtyard-entry") ?? Match("family-boss/courtyard-entry-warm") : null;

    public ScreenPoint? ReadAbyssResultContinue(Mat upright)
    {
        PrepareUprightGray(upright);
        return Match("abyss/result-continue");
    }
    internal WorkshopPanel ReadWorkshop(Mat upright)
    {
        PrepareUprightGray(upright);
        return ReadPreparedWorkshop();
    }

    internal WorkshopPanel ReadPreparedWorkshop()
    {
        if (Match("workshop/tasks") is not null) return WorkshopPanel.Tasks;
        if (Match("workshop/detail") is not null && Match("workshop/solo") is not null) return WorkshopPanel.Details;
        if (Match("workshop/title") is null) return WorkshopPanel.None;
        if (Match("workshop/challenges") is not null) return WorkshopPanel.Challenges;
        return Match("workshop/tab") is not null ? WorkshopPanel.Hub : WorkshopPanel.None;
    }
    internal ScreenPoint? OpenOniHallCard()
    {
        if (Match("weekend-oni/hall-card") is not { } title) return null;
        Rect end = new(Math.Clamp(title.X + 39, 0, 1196), 633, 84, 48);
        return Match("weekend-oni/hall-open", end) is not null ? new(title.X, 390) : null;
    }
    internal bool ReadOniLobby() => Match("weekend-oni/lobby-title") is not null &&
        Match("weekend-oni/lobby-ranks") is not null;
    internal ScreenPoint? BrawlStart() => templates.ContainsKey("weekend-brawl/lobby-title") &&
        Match("weekend-brawl/lobby-title") is not null ? Match("weekend-brawl/start") : null;
    internal ScreenPoint? BrawlIntro() => templates.ContainsKey("weekend-brawl/intro-title") &&
        Match("weekend-brawl/intro-title", dimmed: true) is not null
            ? OptionalBrawl("guide-first") ?? OptionalBrawl("guide-next") ?? Match("weekend-brawl/intro-enter")
            : null;
    internal bool IsBrawlIntroPage() => OptionalBrawl("intro-title") is not null && OptionalBrawl("intro-enter") is not null;
    internal ScreenPoint? OptionalBrawl(string name, Rect? area = null, bool dimmed = false) =>
        templates.ContainsKey("weekend-brawl/" + name) ? Match("weekend-brawl/" + name, area, dimmed: dimmed) : null;

    // On a cold start or after an unexpected jump, dismiss only confirmed post-match
    // pages and overlays. Never enter a match, spend a relay, or report a settlement here.
    internal ScreenPoint? ReadBrawlRecoveryExit(Mat upright)
    {
        if (!templates.ContainsKey("weekend-brawl/result-points") && !templates.ContainsKey("weekend-brawl/trail-finish") &&
            !templates.ContainsKey("weekend-brawl/chest-title")) return null;
        if (OptionalBrawl("trail-finish") is not null && OptionalBrawl("trail-return") is { } trail) return trail;
        if (OptionalBrawl("result-points", dimmed: true) is not null && OptionalBrawl("result-confirm") is { } result) return result;
        if (OptionalBrawl("chest-title") is not null && OptionalBrawl("chest-silver") is not null) return new(650, 24);
        if (OptionalBrawl("chest-reward") is not null && OptionalBrawl("chest-confirm") is { } reward &&
            OptionalBrawl("lobby-title", dimmed: true) is not null) return reward;
        if (OptionalBrawl("battle-end") is not null && OptionalBrawl("end-continue") is { } next) return next;
        return WeekendVision.Share(upright, new(310, 255, 660, 23),
                static p => p.Item0 >= 200 && p.Item1 >= 160 && p.Item0 - p.Item2 >= 34, step: 4) >= .25 &&
            OptionalBrawl("battle-end", dimmed: true) is not null ? new(640, 689) : null;
    }
    internal GameScreen? ReadTeamRoomFooter(FrameStamp frame) =>
        Match("prepared") is not null ? new(frame, GameScene.TeamRoom) :
        Match("ready") is { } ready ? new(frame, GameScene.TeamRoom, Ready: ready) : null;
    internal GameScreen? ReadVerifiedSRoom(FrameStamp frame) =>
        BountyMatches("room-grade-S") && BountyMatches("room-footer") ? ReadTeamRoomFooter(frame) : null;
    public bool IsReverseSettlement() => Match("result-boss") is not null;
    internal bool ReserveHayabusaWeapons { get; set; }
    internal bool RetryUnspentHayabusaWeapons { set { if (guidance is not null) guidance.RetryUnspentWeapons = value; } }
    internal bool IsHayabusaWeaponRetry(ScreenPoint point) => guidance?.IsWeaponRetry(point) == true;
    internal bool LearnedHayabusaDodge { get; set; }
    internal ScreenPoint? HayabusaEmergencyWeapon => guidance?.EmergencyWeapon;
    public void AcceptHayabusaAdvice(GameScreen screen, HayabusaAdvice action, Task<bool>? pressed = null) =>
        guidance?.Accepted(action, screen.Frame, pressed);

    internal GameScreen? ReadRewardSplash(FrameStamp frame, Mat upright)
    {
        // The item tiles and heading vary, but the blue splash and its button stay in place.
        static bool Blue(Vec4b p) => p.Item2 >= 85 && p.Item2 - p.Item0 >= 38 && p.Item2 - p.Item1 >= 22;
        if (WeekendVision.Share(upright, new(150, 309, 205, 130), Blue, step: 8) < .65 ||
            WeekendVision.Share(upright, new(925, 309, 205, 130), Blue, step: 8) < .65 ||
            WeekendVision.Share(upright, new(588, 324, 104, 80), Blue, step: 8) < .70 ||
            WeekendVision.Share(upright, new(150, 535, 205, 65), static p => p.Item2 < 78, step: 8) < .70)
            return null;
        PrepareUprightGray(upright);
        return Match("daily-cleanup/mail-confirm") is { } confirm
            ? new(frame, GameScene.Reward, ConfirmResult: confirm) : null;
    }

    private GameScreen? ReadReward(FrameStamp frame)
    {
        if (ReadDrawReward(frame) is { } draw) return draw;
        if (Match("daily-cleanup/reward-continue") is not null)
            return new(frame, GameScene.Reward, ConfirmResult: new(1130, 590));
        if (Match("daily-cleanup/reward") is not null)
            return new(frame, GameScene.Reward, ConfirmResult: Match("daily-cleanup/confirm"));
        return Match("daily-cleanup/reward-banner") is not null && Match("daily-cleanup/confirm") is { } confirm
            ? new(frame, GameScene.Reward, ConfirmResult: confirm) : null;
    }

    internal GameScreen? ReadDrawReward(FrameStamp frame)
    {
        if (Match("daily-cleanup/weapon-result-repeat") is not null &&
            Match("daily-cleanup/weapon-result-confirm") is { } weapon)
            return new(frame, GameScene.Reward, ConfirmResult: weapon);
        if (Match("daily-cleanup/curse-result-repeat") is not null &&
            Match("daily-cleanup/confirm", new(410, 635, 108, 64)) is { } curse)
            return new(frame, GameScene.Reward, ConfirmResult: curse);
        return null;
    }

    public GameScreen ReadDailyBounty(FrameStamp frame, Mat upright)
    {
        PrepareUprightGray(upright);
        return ReadPreparedDailyBounty(frame, upright);
    }

    internal GameScreen ReadPreparedDailyBounty(FrameStamp frame, Mat upright)
    {
        if (PresetSwitch.IsVisible(upright, rgba: true)) return new(frame, GameScene.DefaultPreset);
        if (ReadBountyDefeat(frame) is { } defeat) return defeat;
        if (ReadReward(frame) is { } reward) return reward;
        var page = ReadBountyPage(GameScene.Unknown);
        return page switch
        {
            GameScene.Unknown => ReadGray(frame, upright, rgba: true),
            GameScene.TeamRoom => ReadTeamRoomFooter(frame) ?? new(frame, page),
            GameScene.Settlement => new(frame, page, ConfirmResult: Match("result-confirm")),
            _ => new(frame, page)
        };
    }

    internal GameScreen? ReadBountyDefeat(FrameStamp frame)
    {
        // Regional defeat draws the shared labels against a much darker background.
        if (Match("bounty-daily/defeat-confirm") is not { } button ||
            Match("bounty-daily/defeat-damage", dimmed: true) is null ||
            Match("hayabusa-defeat", threshold: .84, dimmed: true) is null)
            return null;
        return new(frame, GameScene.BountyDefeat, ConfirmResult: button, Back: button);
    }

    internal GameScreen? ReadBountyVictory(FrameStamp frame, ScreenPoint? confirm) =>
        confirm is not null &&
        (BountyMatches("daily-result-title") || BountyMatches("order-result-title"))
            ? new(frame, GameScene.Settlement, Back: confirm, ConfirmResult: confirm) : null;

    public GameScreen DailyBountyScreen(GameScreen common)
    {
        if (common.Scene is GameScene.Home or GameScene.Reward or GameScene.TrainingSetup or GameScene.DefaultPreset
            or GameScene.Login or GameScene.NetworkError)
            return common;
        return common with { Scene = ReadBountyPage(common.Scene) };
    }

    private GameScene ReadBountyPage(GameScene fallback)
    {
        if (BountyMatches("reward-blank-title") && BountyMatches("reward-blank-close"))
            return GameScene.Reward;
        if (BountyMatches("tasks-title") && BountyMatches("tasks-close"))
            return GameScene.BountyTasks;
        if (IsBountySettlement())
            return GameScene.Settlement;
        if (BountyMatches("own-empty"))
            return GameScene.BountyOwnedOrders;
        if (BountyMatches("leave-title") && BountyMatches("leave-room-context"))
            return GameScene.BountyLeaveRoom;
        if (BountyMatches("grade-title"))
            return GameScene.BountyDifficulty;
        if (BountyMatches("free-title"))
            return GameScene.BountyFreeQuota;
        if (BountyMatches("room-footer"))
            return GameScene.TeamRoom;
        if (BountyMatches("daily-title"))
            return GameScene.DailyBounty;
        if (BountyMatches("order-title") || BountyMatches("order-locked-title"))
            return GameScene.BountyOrders;
        if (BountyMatches("hub-title"))
            return GameScene.BountyMenu;
        if (Match("startup-hall-title") is not null)
            return GameScene.Hall;
        return fallback;
    }

    public bool BountyMatches(string label, Rect? area = null) => Match("bounty-daily/" + label, area) is not null ||
        label == "order-title" && Match("bounty-daily/order-title-lower", area) is not null;
    public ScreenPoint? FindHallBounty() => Match("hall-bounty-label") ??
        Match("hall-bounty-right-letter") ?? Match("hall-bounty-left-letter");
    public bool? BountyCardIsLater() => Match("hall-before-bounty") is not null ? true :
        Match("hall-after-bounty") is not null ? false : null;

    public ScreenPoint? OpenIntelligence() =>
        Match("startup-hall-title") is not null && Match("intelligence/hall-title") is not null ? new(373, 389) : null;

    public bool IsHall() => Match("startup-hall-title") is not null;

    public bool IsTrainingMenu() => Match("training-title") is not null && Match("training-parameters") is not null;
    public bool IsReverseBoard() => Match("board-title") is not null;
    public bool IsIntelligenceLobby() => Match("intelligence/home-title") is not null && Match("intelligence/start") is not null;

    public GameScreen? ReadIntelligenceScore(FrameStamp frame) =>
        Match("intelligence-battle/result-title") is not null && Match("intelligence-battle/result-confirm") is { } confirm
            ? new(frame, GameScene.Settlement, ConfirmResult: confirm) : null;

    public ScreenPoint? LeavePracticeResult(Mat rgba)
    {
        return Match("hayabusa-defeat") is not null ? PracticeResultExit(rgba) : null;
    }

    internal static ScreenPoint? PracticeResultExit(Mat rgba) =>
        WeekendVision.Share(rgba, new(421, 653, 147, 49), static p =>
            p.Item0 >= 215 && p.Item1 >= 145 && p.Item2 <= 175) >= .7 &&
        WeekendVision.Share(rgba, new(705, 655, 157, 45), static p =>
            p.Item0 < 120 && p.Item1 > 145 && p.Item2 > 200) >= .5 ? new(495, 679) : null;

    public (int Top, int Bottom)? IntelligenceTaskArea()
    {
        if (Match("intelligence/daily-title") is not { } daily ||
            Match("intelligence/achievement-title") is not { } achievement)
            return null;
        int top = daily.Y + (templates["intelligence/daily-title"].Image.Height + 1) / 2 + 2;
        int bottom = achievement.Y - templates["intelligence/achievement-title"].Image.Height / 2 - 6;
        return bottom - top >= 60 ? (top, bottom) : null;
    }

    public ScreenPoint? ClaimIntelligenceReward(Rect row) => Match("intelligence-tasks/claim-label", row);
    public bool IntelligenceRewardClaimed(Rect row) => Match("intelligence-tasks/claimed-label", row) is not null;

    internal ScreenPoint? MatchOptional(string name) => templates.ContainsKey(name) ? Match(name) : null;
    internal ScreenPoint? MatchOptional(string name, Rect area) =>
        templates.ContainsKey(name) ? Match(name, area) : null;

    internal ScreenPoint? MatchWhenDimmed(string name) =>
        templates.ContainsKey(name) ? Match(name, dimmed: true) : null;

    internal ScreenPoint? Match(string name, Rect? searchArea = null, double? threshold = null, bool dimmed = false,
        bool skipPreview = false)
    {
        // Only the live recognition thread records the tail of template queries.
        var trace = RunDiagnostics.FrameMatches;
        if (trace is null) return MatchCore(name, searchArea, threshold, dimmed, skipPreview);
        matcher.ClearScore();
        var point = MatchCore(name, searchArea, threshold, dimmed, skipPreview);
        trace.Record(name, threshold ?? templates[name].Threshold, matcher.LastScore, point);
        return point;
    }

    private ScreenPoint? MatchCore(string name, Rect? searchArea, double? threshold, bool dimmed, bool skipPreview)
    {
        ScreenTemplate template = templates[name];
        Rect area = searchArea ?? template.Search;
        if (brawlHud is { } model && weekendFrame is { } frame && model.Covers(name, area))
        {
            double minimum = threshold ?? template.Threshold;
            // Every model candidate is verified against this same grayscale area.
            // A proven negative saves launching the entire group for a missing menu.
            if (!model.HasResult(frame) && !matcher.MayMatch(template, area, minimum, dimmed)) return null;
            foreach (var peak in model.ReadGray(frame, gray).Peaks)
            {
                if (peak.Kind != name || peak.Bounds.X < area.X || peak.Bounds.Y < area.Y ||
                    peak.Bounds.Right > area.Right || peak.Bounds.Bottom > area.Bottom)
                    continue;
                if (template.Mask is null && peak.Confidence < minimum - .02) continue;
                // GPU scores can saturate across adjacent pixels. Refine only ONNX's local candidate,
                // retaining the existing foreground and brightness checks at the aligned position.
                const int refine = 4;
                int x = Math.Max(area.X, peak.Bounds.X - refine), y = Math.Max(area.Y, peak.Bounds.Y - refine);
                int right = Math.Min(area.Right, peak.Bounds.Right + refine), bottom = Math.Min(area.Bottom, peak.Bounds.Bottom + refine);
                if (matcher.MatchOriginal(gray, template, new Rect(x, y, right - x, bottom - y), minimum, dimmed) is { } point)
                    return point;
            }
            return null;
        }
        return matcher.Match(template, area, threshold, dimmed, skipPreview);
    }

    private ScreenPoint? FindHomeFriends() => FindHomeCaption(FriendsCaption, 27, "daily-cleanup/friend-home");

    private ScreenPoint? FindHomeMonthly() => FindHomeCaption(ActivitiesCaption, 29, "daily-cleanup/home-monthly");

    private ScreenPoint? FindHomeCaption(string caption, int above, string legacy, int legacyAbove = 0)
    {
        // Installed builds use foreground only. A present but obscured caption must not fall back to icon pixels.
        bool hasCaption = templates.ContainsKey(caption);
        if (Match(hasCaption ? caption : legacy) is not { } point)
            return null;
        return point with { Y = point.Y - (hasCaption ? above : legacyAbove) };
    }

    internal void SetWeekendFrame(FrameStamp stamp) => weekendFrame = stamp;

    public void Dispose()
    {
        foreach (var template in templates.Values)
            template.Dispose();
        matcher.Dispose();
        regionalFeedbackPrevious?.Dispose();
        regionalFeedbackUpright?.Dispose();
        regionalFeedbackGray?.Dispose();
        intelligenceEvidence.Dispose();
        guidance?.Dispose();
        matches.Dispose();
    }
}
