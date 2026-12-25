namespace Ninja3Worker;

internal static class Activities
{
    private static readonly Dictionary<string, Action<string>> checks = new(StringComparer.Ordinal);
    internal static string[] Ids => checks.Keys.Order(StringComparer.Ordinal).ToArray();

    internal sealed class Slot<T>(T builtin, string[] ids) where T : Delegate
    {
        public T Factory => For(ids[0]);

        public T For(string id, string? directory = null) => Array.IndexOf(ids, id) >= 0
            ? ActivityPlugins.Resolve(id, builtin, directory) : throw new ArgumentOutOfRangeException(nameof(id));
    }

    private static Slot<T> Register<T>(T builtin, params string[] ids) where T : Delegate
    {
        foreach (string id in ids) checks.Add(id, path => ActivityPlugins.Verify(id, path, builtin));
        return new(builtin, ids);
    }

    internal static void Verify(string id, string path)
    {
        if (!checks.TryGetValue(id, out var verify)) throw new ArgumentException($"未知活动 {id}");
        verify(path);
    }

    internal static readonly Slot<Func<string, OcrQueue, bool, Action<string>, IFamilyBossActivity>> FamilyBoss =
        Register<Func<string, OcrQueue, bool, Action<string>, IFamilyBossActivity>>(Ninja3Worker.FamilyBoss.Create, "family-boss", "family-boss-invite");
    internal static readonly Slot<DailyBountyFactory> DailyBounty =
        Register<DailyBountyFactory>(Ninja3Worker.DailyBounty.Create, "bounty", "bounty_s", "bounty_order", "bounty-invite");
    internal static readonly Slot<FamilyAbyssChallengeFactory> FamilyAbyssChallenge =
        Register<FamilyAbyssChallengeFactory>(Ninja3Worker.FamilyAbyssChallenge.Create, "family-abyss", "family-abyss-rewards");
    internal static readonly Slot<Func<string, OcrQueue, bool, bool, Action<string>, FamilyWarProgress, IActivityStatus>> FamilyWarActivity =
        Register<Func<string, OcrQueue, bool, bool, Action<string>, FamilyWarProgress, IActivityStatus>>(Ninja3Worker.FamilyWarActivity.Create, "family-war");
    internal static readonly Slot<Func<string, IActivityStatus>> MailboxRewards =
        Register<Func<string, IActivityStatus>>(Ninja3Worker.MailboxRewards.Create, "mail");
    internal static readonly Slot<Func<string, OcrQueue, IActivity<SignInDecision>>> MonthlySignIn =
        Register<Func<string, OcrQueue, IActivity<SignInDecision>>>(Ninja3Worker.MonthlySignIn.Create, "monthly");
    internal static readonly Slot<Func<string, Func<bool>, IActivity>> LimitedSignIn =
        Register<Func<string, Func<bool>, IActivity>>(Ninja3Worker.LimitedSignIn.Create, "limited");
    internal static readonly Slot<Func<string, OcrQueue, FreeDailyKind, IActivity>> FreeDailyAttempt =
        Register<Func<string, OcrQueue, FreeDailyKind, IActivity>>(Ninja3Worker.FreeDailyAttempt.Create, "blessing", "weapon", "curse");
    internal static readonly Slot<Func<string, OcrQueue, bool, IActivity>> CoinShop =
        Register<Func<string, OcrQueue, bool, IActivity>>(Ninja3Worker.CoinShop.Create, "bounty_shop", "daily_shop");
    internal static readonly Slot<Func<string, OcrQueue, DailyProgress, IHouseActivity>> HouseTraining =
        Register<Func<string, OcrQueue, DailyProgress, IHouseActivity>>(Ninja3Worker.HouseTraining.Create, "house");
    internal static readonly Slot<Func<string, OcrQueue, DailyProgress, DateOnly, IActivity>> FriendRice =
        Register<Func<string, OcrQueue, DailyProgress, DateOnly, IActivity>>(Ninja3Worker.FriendRice.Create, "friend_rice");
    internal static readonly Slot<Func<string, OcrQueue, Func<DateTimeOffset?>, IVillageActivity>> VillageSweep =
        Register<Func<string, OcrQueue, Func<DateTimeOffset?>, IVillageActivity>>(Ninja3Worker.VillageSweep.Create, "village");
    internal static readonly Slot<Func<string, OcrQueue, IActivity>> RankRewards =
        Register<Func<string, OcrQueue, IActivity>>(Ninja3Worker.RankRewards.Create, "rank");
    internal static readonly Slot<PetPatrolFactory> PetPatrol =
        Register<PetPatrolFactory>(Ninja3Worker.PetPatrol.Create, "pet_feed");
    internal static readonly Slot<Func<string, OcrQueue, IActivity>> ArenaRewards =
        Register<Func<string, OcrQueue, IActivity>>(Ninja3Worker.ArenaRewards.Create, "arena_reward");
    internal static readonly Slot<Func<string, OcrQueue, BudoProgress, Action<string>, IActivityStatus>> BudoActivity =
        Register<Func<string, OcrQueue, BudoProgress, Action<string>, IActivityStatus>>(Ninja3Worker.BudoActivity.Create, "budo");
    internal static readonly Slot<Func<string, OcrQueue, DailyProgress, DateOnly, Action<string>, Func<int>, IActivity<bool>>> ArenaGale =
        Register<Func<string, OcrQueue, DailyProgress, DateOnly, Action<string>, Func<int>, IActivity<bool>>>(Ninja3Worker.ArenaGale.Create, "arena_gale");
    internal static readonly Slot<Func<string, OcrQueue, DailyProgress, IActivity>> LandladyQuiz =
        Register<Func<string, OcrQueue, DailyProgress, IActivity>>(Ninja3Worker.LandladyQuiz.Create, "landlady_quiz");
    internal static readonly Slot<Func<string, OcrQueue, IAbyssPreparation>> AbyssPreparation =
        Register<Func<string, OcrQueue, IAbyssPreparation>>(Ninja3Worker.AbyssPreparation.Create, "abyss");
    internal static readonly Slot<Func<string, OcrQueue, IActivity>> XumiTrials =
        Register<Func<string, OcrQueue, IActivity>>(Ninja3Worker.XumiTrials.Create, "xumi");
    internal static readonly Slot<WeekendRotationFactory> WeekendRotation =
        Register<WeekendRotationFactory>(Ninja3Worker.WeekendRotation.Create, "weekend-rotation");
    internal static readonly Slot<WeekendOniFactory> WeekendOni =
        Register<WeekendOniFactory>(Ninja3Worker.WeekendOni.Create, "oni");
    internal static readonly Slot<WeekendBrawlFactory> WeekendBrawl =
        Register<WeekendBrawlFactory>(Ninja3Worker.WeekendBrawl.Create, "brawl");
    internal static readonly Slot<WeekendRaceFactory> WeekendRace =
        Register<WeekendRaceFactory>(Ninja3Worker.WeekendRace.Create, "multiplayer", "samescreen");
    internal static readonly Slot<IntelligenceActivityFactory> IntelligenceActivity =
        Register<IntelligenceActivityFactory>(Ninja3Worker.IntelligenceActivity.Create, "intelligence");
    internal static readonly Slot<Func<string, OcrQueue, IActivityStatus>> BattlePassRewards =
        Register<Func<string, OcrQueue, IActivityStatus>>(Ninja3Worker.BattlePassRewards.Create, "battle_pass");
    internal static readonly Slot<CreativeWorkshopFactory> CreativeWorkshop =
        Register<CreativeWorkshopFactory>(Ninja3Worker.CreativeWorkshop.Create, "workshop");
    internal static readonly Slot<RegionalBossFactory> RegionalBoss =
        Register<RegionalBossFactory>(Ninja3Worker.RegionalBoss.Create, "regional_boss");
    internal static readonly Slot<Func<string, Action<string>, bool, IActivity>> WarmSnow =
        Register<Func<string, Action<string>, bool, IActivity>>(WarmSnowDaily.Create, "warm_snow");
    internal static readonly Slot<Func<string, OcrQueue, Action<string>, IActivityStatus>> WarmSnowMulti =
        Register<Func<string, OcrQueue, Action<string>, IActivityStatus>>(WarmSnowMultiplayer.Create, "warm_snow_multi");
    internal static readonly Slot<TrainingProbeFactory> TrainingProbe =
        Register<TrainingProbeFactory>(Ninja3Worker.TrainingProbe.Create, "training-probe");
    internal static readonly Slot<BattleSceneRuleFactory> TrainingBattleRules =
        Register<BattleSceneRuleFactory>(TrainingCombatRules.Create, "training-combat");
    internal static readonly Slot<ReverseBountyFactory> ReverseBounty =
        Register<ReverseBountyFactory>(Ninja3Worker.ReverseBounty.Create, "reverse-bounty");
    internal static readonly Slot<BossDodgeFactory> BossDodgePolicy =
        Register<BossDodgeFactory>(Ninja3Worker.BossDodgePolicy.Create, "boss-profile");
    internal static readonly Slot<HayabusaTrialFactory> HayabusaTrial =
        Register<HayabusaTrialFactory>(Ninja3Worker.HayabusaTrial.Create, "hayabusa");
}

internal delegate IBountyActivity DailyBountyFactory(string assets, OcrQueue ocr, char grade, IBountyRankMatcher? rank,
    bool activeInvite, bool passiveInvite, Action? quotaExhausted = null, bool invitedMatch = false,
    Func<bool>? giveOrdersPriority = null, bool regularHandlesSocial = false, Action<string>? status = null,
    Action<BountySocialGoal>? targetsChanged = null, BountyRewardQuotas? rewardQuotas = null, string? altName = null,
    int joinInterval = 30, bool ownedOrdersOnly = false);
internal delegate IFamilyAbyssActivity FamilyAbyssChallengeFactory(string assets, OcrQueue ocr, FamilyAbyssOptions options,
    bool rewards, Action<string> status, Func<int> completedChallenges, Action<string> recordChallenge,
    Func<DateTimeOffset>? clock = null, Action<int>? syncChallenges = null);
internal delegate IPetActivity PetPatrolFactory(string assets, OcrQueue ocr, string reward, int materialsLeft = PetPatrol.DailyLimit);
internal delegate IWeekendRotation WeekendRotationFactory(string assets, OcrQueue ocr, IReadOnlyDictionary<string, string> options,
    Func<string, string, Task<DailySequence.Entry>> startActivity, Action<string> status,
    Func<DateTimeOffset>? clock = null);
internal delegate IActivity WeekendOniFactory(string assets, OcrQueue ocr, int bountySquad, Action<string> status,
    Action? victory = null, Func<DateTimeOffset>? clock = null, bool regionRecruit = false,
    BountySquadMemory? squadMemory = null);
internal delegate IActivity WeekendBrawlFactory(string assets, OcrQueue ocr, string mode, WeekendMatchProgress matches,
    Action<string> status, Action matchFinished, WeekendModel? hud = null, bool ownsHud = false);
internal delegate IActivity WeekendRaceFactory(string assets, OcrQueue ocr, WeekendModel model, string activity, string mode,
    WeekendMatchProgress? progress = null, Action? matchFinished = null, bool ownsModel = false);
internal delegate IActivity IntelligenceActivityFactory(string assets, OcrQueue ocr, IntelligencePortraits portraits, bool continuous,
    Action? matchFinished = null, Func<DateTimeOffset>? clock = null);
internal delegate IActivityStatus CreativeWorkshopFactory(string assets, OcrQueue ocr, Action<string> status, DailyProgress? progress = null);
internal delegate IActivity RegionalBossFactory(string assets, DailyProgress progress,
    Action<string>? status = null, Func<long>? clock = null,
    int joinInterval = 30);
