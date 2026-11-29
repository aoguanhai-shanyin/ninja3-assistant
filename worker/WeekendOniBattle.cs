using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class WeekendOniBattle(string assets) : IDisposable
{
    private readonly BountyBattleReader reader = new(assets);
    private readonly BountyBattle combat = new(autoRuns: true);
    private long generation;
    private bool fighting;

    public bool Update(FrameStamp frame, Mat rgba, TouchLoop touch)
    {
        if (frame.Generation != generation)
        {
            Reset(frame, touch);
            generation = frame.Generation;
        }
        var state = reader.Read(frame, rgba, chargeThroughoutBattle: true);
        if (!state.Active)
        {
            if (fighting) Reset(frame, touch);
            return false;
        }

        fighting = true;
        if (state.Ninjutsu is null && state.FollowUpNinjutsu is null)
            state = state with { Ninjutsu = AbyssVision.FullFamilyGauge(rgba) };
        combat.Update(state, touch, hud: rgba);
        return true;
    }

    public void Reset(FrameStamp frame, TouchLoop touch)
    {
        if (fighting) combat.Reset(frame, touch);
        fighting = false;
        reader.Reset();
    }

    public void Dispose() => reader.Dispose();
}
