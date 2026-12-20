using OpenCvSharp;

namespace Ninja3Worker;

internal enum SkillStart { AsSoonAsReady, AfterBossAppears }

// TouchLoop validates each submitted plan. Observations without a tap must
// also be ordered: an older HUD cannot arm a second press or undo a newer stop.
internal struct BattleFrameOrder
{
    private FrameStamp latest;

    internal readonly long Generation => latest.Generation;

    internal bool Advance(FrameStamp frame, TouchLoop touch, bool stopping = false)
    {
        if (stopping && frame == latest) return touch.IsCurrent(frame);
        if (frame.Generation == latest.Generation &&
            (frame.Sequence <= latest.Sequence || frame.CapturedAt < latest.CapturedAt)) return false;
        if (frame.CapturedAt > Qpc.Now || !touch.IsCurrent(frame)) return false;
        latest = frame;
        return true;
    }
}

internal readonly record struct BattleIntent(bool Skate, bool StayLow, bool Ninjutsu, bool Weapons,
    SkillStart NinjutsuStart = SkillStart.AsSoonAsReady, SkillStart WeaponStart = SkillStart.AsSoonAsReady)
{
    public static BattleIntent FromHud(BountyBattleScreen screen) =>
        new(screen.Terrain == BountyTerrain.Ground && !screen.OnRope, screen.LowCoinBand, true, true);
}

// A scene contributes intent, not touch plans or ownership of shared controllers.
// Its activity/plugin instance owns the rule object and can detach it at a scene boundary.
internal interface IBattleSceneRule : IDisposable
{
    BattleIntent Apply(BountyBattleScreen screen, Mat rgba, BattleIntent baseline);
}

internal sealed class BattleKernel(string? assets, NinjutsuMode mode = NinjutsuMode.Bounty,
    BloodShadowLayout? layout = null, bool trainingWeapons = false, bool requireBossBar = true) : IDisposable
{
    internal BattleMovement Movement { get; } = new();
    internal BattleNinjutsu Ninjutsu { get; } = new(mode, assets,
        layout ?? (assets is null ? null : BloodShadowLayout.ForWorker()));
    // Ordinary combat can retry a still-ready weapon. The training probe and
    // Hayabusa's reserved casts keep their separate, explicit retry policy.
    internal HayabusaWeapons Weapons { get; } = new(readTrainingCountdown: trainingWeapons, allowSecondStage: true,
        requireBossBar: requireBossBar, verifyWeapons: !trainingWeapons && mode != NinjutsuMode.Hayabusa);
    private long lastWeapon, lowCoinsUntil;
    private BattleFrameOrder decisions, weaponFrames;
    private Task<bool>? weaponPress;
    internal void DriveGround(FrameStamp frame, TouchLoop touch, bool enabled, bool lowCoinBand = false)
    {
        if (!enabled)
        {
            lowCoinsUntil = 0;
            Movement.Stop(frame, touch);
            return;
        }
        if (lowCoinBand) lowCoinsUntil = frame.CapturedAt + Qpc.Milliseconds(300);
        Movement.GroundSkate(frame, touch, stayLow: frame.CapturedAt < lowCoinsUntil);
    }
    internal long LastWeapon => lastWeapon;
    internal bool WeaponPressPending => weaponPress is { IsCompleted: false };

    internal void UpdateNinjutsu(GameScreen game, TouchLoop touch, ScreenPoint? ready, ScreenPoint? followUp,
        Mat? rgba = null, bool rewardQuotaExhausted = false, Action<string>? status = null,
        Action<Task<bool>>? submitted = null) =>
        Ninjutsu.Update(game, touch, ready, followUp, rgba, rewardQuotaExhausted, status, submitted);

    // Layout and suppression come from the current activity. The full cast/ack/recast stays here.
    internal bool TryWeapon(GameScreen game, TouchLoop touch, Mat? rgba, int? innerY, int hold = 35,
        ScreenPoint? first = null, Action<string>? report = null, bool allowed = true,
        bool suppressed = false, int minimumGapMs = 75, bool confirmCooldown = false, bool singleReadyFrame = false,
        ScreenPoint? sceneSkill = null)
    {
        long now = game.Frame.CapturedAt;
        long previous = weaponFrames.Generation;
        if (!game.Is(GameScene.Battle) || Qpc.Now - now > Qpc.Milliseconds(200) ||
            !weaponFrames.Advance(game.Frame, touch)) return false;
        if (previous != 0 && previous != game.Frame.Generation) ResetWeaponState();
        var offer = rgba is null ? null : Weapons.Observe(rgba, first, now, innerY, confirmCooldown, singleReadyFrame);
        if (rgba is not null && Weapons.CooldownConfirmed is { } spent)
            report?.Invoke($"已确认{(spent.X == 634 ? "连携" : "武器")}进入冷却 ({spent.X},{spent.Y})。");

        // A card or a pending press owns finger 4, but still observe this HUD.
        // Observe ranks recasts above new weapons/links. A visible scene skill
        // (e.g. Xumi formation) takes precedence over retrying an unspent icon.
        if (suppressed || WeaponPressPending) return false;
        bool second = offer.HasValue && Weapons.SecondStageOffer == offer;
        if ((!allowed && !second) || !GapElapsed(minimumGapMs)) offer = null;
        bool useSceneSkill = sceneSkill.HasValue && GapElapsed(400) &&
            (offer is null || Weapons.RetryOffer == offer);
        if ((useSceneSkill ? sceneSkill : offer) is not { } point ||
            BattleNinjutsu.Submit(game, touch, point, finger: 4, hold: useSceneSkill ? 20 : hold) is not { } receipt)
            return false;
        weaponPress = receipt;
        // Race items reuse finger 4. Time their exclusion from submission so
        // processing a late image cannot consume the weapon's entire hold.
        lastWeapon = Weapons.MultiplayerRace ? Qpc.Now : now;
        if (useSceneSkill) return true;
        int retry = Weapons.RetryNumber;
        Weapons.Accepted(point, receipt);
        if (retry > 1)
            report?.Invoke($"武器仍就绪，已提交第 {retry} 次补按 ({point.X},{point.Y})。");
        else if (retry == 1)
            report?.Invoke($"武器仍就绪，已提交一次补按 ({point.X},{point.Y})。");
        else
            report?.Invoke($"已提交{(point.X == 634 ? "连携" : second ? "武器二段" : "武器一段")} ({point.X},{point.Y})。");
        return true;

        bool GapElapsed(int ms) => lastWeapon == 0 || now - lastWeapon >= Qpc.Milliseconds(ms);
    }

    internal void ResetWeaponState()
    {
        lastWeapon = 0;
        weaponPress = null;
        Weapons.Reset();
    }

    internal void ResetWeapons(FrameStamp frame, TouchLoop touch)
    {
        if (lastWeapon != 0) touch.Revoke(frame, 4);
        ResetWeaponState();
    }

    private IBattleSceneRule? rule;
    private long generation = -1;
    private long lastBattle;
    private bool bossSeen;

    public void ReplaceRule(IBattleSceneRule? next, FrameStamp frame, TouchLoop touch)
    {
        if (ReferenceEquals(rule, next)) return;
        Stop(frame, touch);
        var old = rule;
        rule = next;
        old?.Dispose();
    }

    public void Decide(BountyBattleScreen screen, Mat rgba, TouchLoop touch, Action<string>? report = null)
    {
        var frame = screen.Frame;
        if (!decisions.Advance(frame, touch, stopping: !screen.Active)) return;
        if (frame.Generation != generation)
        {
            Stop(frame, touch);
            generation = frame.Generation;
        }
        if (!screen.Active)
        {
            Movement.Stop(frame, touch);
            if (lastBattle != 0 && (Ninjutsu.AwaitingVisibleBranch(frame.CapturedAt) ||
                Ninjutsu.HadRecentHudCast(frame.CapturedAt)))
                Ninjutsu.Update(new GameScreen(frame, GameScene.Battle), touch, null, null, rgba, status: report);
            else if (lastBattle != 0 && (!Ninjutsu.HasCharacterInput ||
                frame.CapturedAt - lastBattle > Qpc.Milliseconds(3_000)))
                // A short character cut-in can hide the battle HUD after the primary press.
                // Retain the sequence without issuing any touch while that HUD is unconfirmed.
                Stop(frame, touch);
            return;
        }
        lastBattle = frame.CapturedAt;
        bossSeen |= screen.Terrain == BountyTerrain.Boss;
        var baseline = BattleIntent.FromHud(screen);
        var intent = rule?.Apply(screen, rgba, baseline) ?? baseline;
        var active = new GameScreen(frame, GameScene.Battle);

        DriveGround(frame, touch, baseline.Skate && intent.Skate, intent.StayLow);

        if (intent.Ninjutsu)
        {
            Ninjutsu.ObserveCharacter(rgba, frame.CapturedAt);
            bool mayStart = intent.NinjutsuStart == SkillStart.AsSoonAsReady || bossSeen;
            var followUp = mayStart || Ninjutsu.HadRecentHudCast(frame.CapturedAt)
                ? screen.FollowUpNinjutsu : null;
            var ready = mayStart && followUp is null
                ? Ninjutsu.ReadPrimary(rgba, screen.Ninjutsu, knownLower: screen.OnRope,
                    includePortrait: !screen.OnRope)
                : null;
            Ninjutsu.Update(active, touch, ready, followUp, rgba, status: report);
        }
        else
            Ninjutsu.Stop(frame, touch);

        if (!intent.Weapons)
            ResetWeapons(frame, touch);
        else
            TryWeapon(active, touch, rgba, innerY: null, report: report,
                allowed: intent.WeaponStart == SkillStart.AsSoonAsReady || bossSeen);
    }

    public void Stop(FrameStamp frame, TouchLoop touch)
    {
        DriveGround(frame, touch, false);
        Ninjutsu.Stop(frame, touch);
        ResetWeapons(frame, touch);
        lastBattle = 0;
        bossSeen = false;
    }

    public void Dispose()
    {
        rule?.Dispose();
        Ninjutsu.Dispose();
    }
}
