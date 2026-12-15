namespace Ninja3Worker;

// Guanri spends one charge before Wuxiang, then uses its confirmed five-second
// free-fire window. A native receipt is not proof that Wuxiang started.
internal sealed class WarmSnowGuanri
{
    internal const int BurstMs = 5000, FlightGapMs = 260;
    private int confirmedLeft;
    private long lastLeft = -1, rightAt = -1, burstUntil = -1;
    private bool rightConfirmed;
    private Task<bool>? pending;
    private WarmSnowSchoolSkills.SlotId submitted;
    internal bool HasPendingInput => pending is { IsCompleted: false };

    internal WarmSnowSchoolSkills.Offer? Observe(WarmSnowBattleControls controls, bool allowInput,
        long now, Action<string>? status, bool allowCounter = true)
    {
        if (pending is { IsCompleted: true } receipt)
        {
            if (receipt.IsCompletedSuccessfully && receipt.Result)
            {
                if (submitted == WarmSnowSchoolSkills.SlotId.Flight)
                    confirmedLeft++;
            }
            else if (submitted == WarmSnowSchoolSkills.SlotId.Counter) rightAt = -1;
            pending = null;
        }
        if (rightAt >= 0 && !rightConfirmed && controls.SchoolCooling && controls.FreeFlight &&
            now - rightAt <= Qpc.Milliseconds(1500))
        {
            rightConfirmed = true;
            burstUntil = rightAt + Qpc.Milliseconds(BurstMs);
            status?.Invoke("雪落忍界：贯日的无相已进入冷却，开启五秒免耗窗口。");
        }
        if (rightAt >= 0 && !rightConfirmed && now - rightAt > Qpc.Milliseconds(1500))
            rightAt = -1;
        if (rightConfirmed && controls.SchoolReady && now >= burstUntil)
        {
            rightAt = -1;
            burstUntil = -1;
            rightConfirmed = false;
            confirmedLeft = 0;
        }
        if (!allowInput || pending is not null) return null;
        if (allowCounter && controls.SchoolReady && confirmedLeft > 0 && rightAt < 0 &&
            now - lastLeft >= Qpc.Milliseconds(180))
            return new(WarmSnowSchoolSkills.SlotId.Counter, controls.SchoolButton);
        // Do not race the right slot while awaiting visual confirmation. A
        // fresh left-ready reading is required for every shot, even in burst.
        if ((!allowCounter || !controls.SchoolReady || confirmedLeft == 0) &&
            (rightAt < 0 || rightConfirmed) && (now >= burstUntil || controls.FreeFlight) && controls.FlightReady is { } left &&
            (lastLeft < 0 || now - lastLeft >= Qpc.Milliseconds(
                now < burstUntil ? FlightGapMs : 420)))
            return new(WarmSnowSchoolSkills.SlotId.Flight, left);
        return null;
    }

    internal void Submitted(WarmSnowSchoolSkills.SlotId slot, long now, Task<bool> receipt)
    {
        pending = receipt;
        submitted = slot;
        if (slot == WarmSnowSchoolSkills.SlotId.Counter) rightAt = now;
        else lastLeft = now;
    }

    internal void Reset()
    {
        pending = null;
        confirmedLeft = 0;
        rightConfirmed = false;
        lastLeft = rightAt = burstUntil = -1;
    }
}
