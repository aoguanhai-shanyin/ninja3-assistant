using OpenCvSharp;

namespace Ninja3Worker;

// Keep an accepted tap separate from a visible cooldown. This also avoids a
// second tap on the same icon while the game is starting its animation.
internal sealed class WarmSnowSchoolSkills
{
    internal enum SlotId { Flight, Counter }
    internal readonly record struct Offer(SlotId Slot, ScreenPoint Point);

    private sealed class Slot
    {
        internal Task<bool>? Pressed;
        internal long IssuedAt = -1, ReadyAt = -1, LastReadyAt = -1;
        internal int Attempts;

        internal void Reset()
        {
            Pressed = null;
            IssuedAt = ReadyAt = LastReadyAt = -1;
            Attempts = 0;
        }
    }

    private readonly Slot flight = new(), counter = new();
    private long lastSchoolTap = -1, lastFlightTap = -1;
    internal bool HasPendingInput => flight.Pressed is { IsCompleted: false } || counter.Pressed is { IsCompleted: false };

    internal Offer? Observe(Mat rgba, WarmSnowBattleControls controls, bool ninjutsuReady, long now, Action<string>? status, bool allowCounter = true)
    {
        bool possible = controls.FlightReady.HasValue || controls.FlightDark || controls.SchoolReady || controls.SchoolCooling;
        bool boss = possible && HasBossBar(rgba);
        ObserveSlot(flight, controls.FlightReady.HasValue, controls.FlightDark, "左侧飞剑进入短暂暗态");
        ObserveSlot(counter, controls.SchoolReady, controls.SchoolCooling, "右侧剑反进入冷却");
        if (!boss || ninjutsuReady || HasPendingInput ||
            lastSchoolTap >= 0 && now - lastSchoolTap < Qpc.Milliseconds(180))
            return null;

        // Launch first if both are ready; no shared-finger writes on the
        // same frame, and the second action uses its own fresh HUD check.
        if (controls.FlightReady is { } left && Eligible(flight) &&
            (lastFlightTap < 0 || now - lastFlightTap >= Qpc.Milliseconds(420)))
            return new(SlotId.Flight, left);
        if (allowCounter && controls.SchoolReady && Eligible(counter)) return new(SlotId.Counter, controls.SchoolButton);
        return null;

        bool Eligible(Slot slot) => slot.Attempts == 0 ||
            slot.Attempts == 1 && slot.ReadyAt >= 0 &&
            now - slot.IssuedAt >= Qpc.Milliseconds(1000) &&
            now - slot.ReadyAt >= Qpc.Milliseconds(160);

        void ObserveSlot(Slot slot, bool ready, bool spent, string state)
        {
            if (slot.Pressed is { IsCompleted: true } pressed)
            {
                if (!pressed.IsCompletedSuccessfully || !pressed.Result) slot.Reset();
                slot.Pressed = null;
            }
            if (!boss || !ready)
            {
                slot.ReadyAt = slot.LastReadyAt = -1;
                if (boss && spent && slot.Attempts != 0 && slot.Pressed is null)
                {
                    slot.Reset();
                    status?.Invoke($"雪落忍界：已确认{state}。");
                }
                return;
            }
            if (slot.LastReadyAt < 0 || now - slot.LastReadyAt > Qpc.Milliseconds(350))
                slot.ReadyAt = now;
            slot.LastReadyAt = now;
        }
    }

    internal void Submitted(SlotId id, long now, Task<bool> receipt)
    {
        Slot slot = id == SlotId.Flight ? flight : counter;
        slot.Pressed = receipt;
        slot.IssuedAt = lastSchoolTap = now;
        if (id == SlotId.Flight) lastFlightTap = now;
        slot.Attempts++;
        slot.ReadyAt = slot.LastReadyAt = -1;
    }

    internal void Reset()
    {
        flight.Reset();
        counter.Reset();
        lastSchoolTap = lastFlightTap = -1;
    }

    internal static bool HasBossBar(Mat rgba)
    {
        if (rgba.Width != FrameLoop.Width || rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return false;
        // A colored interior across consecutive patches, bounded by two dark
        // edges, rejects most scenery even when lit blue, red, or gold.
        int patches = 0;
        for (int x = 450; x < 810; x += 8)
        {
            bool colored = WeekendVision.Share(rgba, new(x, 67, 24, 12), static p =>
                WeekendVision.Maximum(p) > 85 && WeekendVision.Maximum(p) - WeekendVision.Minimum(p) > 90, step: 2) > .38;
            if (!colored ||
                WeekendVision.Share(rgba, new(x, 61, 24, 4), static p => WeekendVision.Maximum(p) < 75, step: 2) <= .75 ||
                WeekendVision.Share(rgba, new(x, 83, 24, 4), static p => WeekendVision.Maximum(p) < 75, step: 2) <= .70)
            {
                patches = 0;
                continue;
            }
            if (++patches >= 4) return true;
        }
        return false;
    }
}
