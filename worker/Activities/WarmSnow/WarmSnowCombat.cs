using OpenCvSharp;

namespace Ninja3Worker;

// The activity supplies only its HUD context. Reuse the battle controller,
// the Abyss full gauge, and the same rune/weapon readers used by Abyss and Hayabusa.
internal sealed class WarmSnowCombat(string assets, bool multiplayer = false) : IDisposable
{
    private readonly BattleNinjutsuReader reader = new(assets, expandedReadyPrompt: true);
    private readonly BattleKernel kernel = new(assets, NinjutsuMode.WarmSnow);
    private BattleNinjutsu Ninjutsu => kernel.Ninjutsu;
    private readonly HayabusaRelayNinjutsu runes = new(assets);
    private readonly WarmSnowSchoolSkills school = new();
    private readonly WarmSnowGuanri guanri = new();

    internal (ScreenPoint? Ready, ScreenPoint? FollowUp) Read(Mat rgba, WarmSnowBattleControls controls,
        bool chaining = false)
    {
        // Only override the shared button location for a confirmed dragon.
        // A relocated primary may have an instruction hand pointing to its own center.
        if (Ninjutsu.UsesHudFollowUp && NinjutsuGauge.IsFull(rgba, 82, 338, 64))
        {
            if (runes.FollowUp(rgba, out bool dragon) is { } lit) return (null, lit);
            if (dragon) return (new ScreenPoint(82, 338), null);
        }
        if (chaining && Ninjutsu.UsesHudFollowUp && reader.ReadMovedBlueContinuation(rgba) is { } moved)
            return (null, moved);
        var (ready, followUp) = reader.ReadButtons(rgba, controls.OnRope, allowWhiteCharge: true);
        if (Ninjutsu.UsesHudFollowUp)
        {
            if (followUp.HasValue) return (null, followUp);
            var rune = runes.FollowUp(rgba, out bool dragonVisible);
            // A spent dragon can outlive its last rune. Ignore the portrait above it.
            if (dragonVisible) return (null, rune);
        }
        return (Ninjutsu.ReadPrimary(rgba, ready, includePortrait: false), null);
    }

    internal void Decide(GameScreen frame, TouchLoop touch, Mat rgba, WarmSnowBattleControls controls,
        Action<string>? status = null, bool holdNinjutsu = false)
    {
        // The generic reader may not know this event's HUD. Only its confirmed
        // pair of movement controls can promote an unknown frame to combat.
        if (frame.Scene == GameScene.Unknown && controls.Left != default && controls.Right != default &&
            controls.Left != controls.Right)
            frame = frame with { Scene = GameScene.Battle };
        if (!frame.Is(GameScene.Battle)) return;
        long now = frame.Frame.CapturedAt;
        Ninjutsu.ObserveCharacter(rgba, now);
        // Ninjutsu owns finger 3; weapons and school skills arbitrate finger 4
        // separately. A weapon press must not skip a valid ninjutsu continuation.
        var skill = holdNinjutsu ? default : Read(rgba, controls, chaining: Ninjutsu.HadRecentHudCast(now));
        if (!holdNinjutsu)
            kernel.UpdateNinjutsu(frame, touch, skill.Ready, skill.FollowUp, rgba, status: status);
        bool normalCast = skill.Ready.HasValue || skill.FollowUp.HasValue;
        if (multiplayer)
        {
            kernel.Weapons.RetryUnspent = true;
            // Observe weapons on every valid battle frame, even while a flight
            // receipt is pending. A ready weapon gets the next free finger-4 turn.
            if (kernel.TryWeapon(frame, touch, rgba, innerY: 618, report: status,
                suppressed: school.HasPendingInput || guanri.HasPendingInput, confirmCooldown: true, singleReadyFrame: true))
                return;
        }
        var offer = controls.Guanri
            ? guanri.Observe(controls, !normalCast && TeamBattleHud.HasBossBar(rgba), now, status, allowCounter: !holdNinjutsu)
            : school.Observe(rgba, controls, normalCast, now, status, allowCounter: !holdNinjutsu);
        if (!kernel.WeaponPressPending && offer is { } technique &&
            BattleNinjutsu.Submit(frame, touch, technique.Point, finger: 4, hold: 35) is { } submitted)
        {
            if (controls.Guanri) guanri.Submitted(technique.Slot, now, submitted);
            else school.Submitted(technique.Slot, now, submitted);
            return;
        }
        if (!multiplayer && !holdNinjutsu)
            kernel.TryWeapon(frame, touch, rgba, innerY: 618,
                suppressed: school.HasPendingInput || guanri.HasPendingInput);
    }

    internal bool AwaitingVisibleBranch(long now) =>
        Ninjutsu.AwaitingVisibleBranch(now) || Ninjutsu.HadRecentHudCast(now);

    internal void ContinueVisibleBranch(GameScreen frame, TouchLoop touch, Mat rgba, Action<string>? status)
    {
        long now = frame.Frame.CapturedAt;
        var followUp = Ninjutsu.HadRecentHudCast(now) && Ninjutsu.UsesHudFollowUp
            ? reader.ReadMovedBlueContinuation(rgba) ?? reader.ReadExpandedButton(rgba).FollowUp : null;
        if (followUp.HasValue || Ninjutsu.AwaitingVisibleBranch(now))
            kernel.UpdateNinjutsu(frame, touch, null, followUp, rgba, status: status);
    }

    internal void Stop(FrameStamp frame, TouchLoop touch)
    {
        kernel.Stop(frame, touch);
        if (school.HasPendingInput || guanri.HasPendingInput) touch.Revoke(frame, 4);
        school.Reset();
        guanri.Reset();
    }

    public void Dispose()
    {
        reader.Dispose();
        runes.Dispose();
        kernel.Dispose();
    }
}
