using OpenCvSharp;

namespace Ninja3Worker;

// The activity supplies only its HUD context. Reuse the battle controller,
// the Abyss full gauge, and the same rune/weapon readers used by Abyss and Hayabusa.
internal sealed class WarmSnowCombat(string assets) : IDisposable
{
    private readonly BattleNinjutsuReader reader = new(assets, expandedReadyPrompt: true);
    private readonly BattleNinjutsu ninjutsu = new(NinjutsuMode.WarmSnow, assets, BloodShadowLayout.ForWorker());
    private readonly HayabusaRelayNinjutsu runes = new(assets);
    private readonly HayabusaWeapons weapons = new();
    private readonly WarmSnowSchoolSkills school = new();
    private readonly WarmSnowGuanri guanri = new();

    internal (ScreenPoint? Ready, ScreenPoint? FollowUp) Read(Mat rgba, WarmSnowBattleControls controls)
    {
        var (ready, followUp) = reader.ReadButtons(rgba, controls.OnRope, allowWhiteCharge: true);
        if (followUp is null && ninjutsu.UsesHudFollowUp)
            followUp = runes.FollowUp(rgba);
        if (followUp is not null) return (null, followUp);
        return (ninjutsu.ReadPrimary(rgba, ready, includePortrait: false, requireGold: true), null);
    }

    internal void Decide(GameScreen frame, TouchLoop touch, Mat rgba, WarmSnowBattleControls controls,
        Action<string>? status = null)
    {
        long now = frame.Frame.CapturedAt;
        ninjutsu.ObserveCharacter(rgba, now);
        var owl = reader.ReadExpandedOwl(rgba);
        bool normalCast;
        if (owl.HasValue || ninjutsu.HasExpandedOwlPress)
        {
            normalCast = owl.HasValue && !ninjutsu.HasExpandedOwlPress;
            ninjutsu.UpdateExpandedOwl(frame, touch, owl,
                ninjutsu.HasExpandedOwlPress && reader.OwlHasReturnedToCorner(rgba), status);
        }
        else
        {
            var skill = Read(rgba, controls);
            ninjutsu.Update(frame, touch, skill.Ready, skill.FollowUp, rgba, status: status);
            normalCast = skill.Ready.HasValue || skill.FollowUp.HasValue;
        }
        var offer = controls.Guanri
            ? guanri.Observe(controls, !normalCast && WarmSnowSchoolSkills.HasBossBar(rgba), now, status)
            : school.Observe(rgba, controls, normalCast, now, status);
        if (offer is { } technique &&
            BattleNinjutsu.Submit(frame, touch, technique.Point, finger: 4, hold: 35) is { } submitted)
        {
            if (controls.Guanri) guanri.Submitted(technique.Slot, now, submitted);
            else school.Submitted(technique.Slot, now, submitted);
            return;
        }
        if (!school.HasPendingInput && !guanri.HasPendingInput && weapons.Observe(rgba, null, now) is { } ready &&
            BattleNinjutsu.Submit(frame, touch, ready, finger: 4, hold: 35) is { } receipt)
            weapons.Accepted(ready, receipt);
    }

    internal bool AwaitingVisibleBranch(long now) =>
        ninjutsu.AwaitingVisibleBranch(now) || ninjutsu.AwaitingExpandedOwlAnimation(now);

    internal void ContinueVisibleBranch(GameScreen frame, TouchLoop touch, Mat rgba, Action<string>? status)
    {
        if (ninjutsu.AwaitingVisibleBranch(frame.Frame.CapturedAt))
            ninjutsu.Update(frame, touch, null, null, rgba, status: status);
    }

    internal void Stop(FrameStamp frame, TouchLoop touch)
    {
        ninjutsu.Stop(frame, touch);
        touch.Revoke(frame, 4);
        weapons.Reset();
        school.Reset();
        guanri.Reset();
    }

    public void Dispose()
    {
        reader.Dispose();
        runes.Dispose();
        ninjutsu.Dispose();
    }
}
