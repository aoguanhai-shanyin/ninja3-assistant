namespace Ninja3Worker;

internal enum WarmSnowClaimAction { None, ClaimRelics, ClaimMonsters, ConfirmReward }

internal readonly record struct WarmSnowClaimStep(WarmSnowClaimAction Action, ScreenPoint? Point = null);

// This flow belongs to one event task, not a generic reward-popup handler.
// Dispatch receipts must come from the event's own TouchLoop action.
internal sealed class WarmSnowClaimFlow
{
    private WarmSnowClaimAction pending;
    private long waitUntil;
    private bool receiptDismissed;

    public bool AwaitingReward => pending != WarmSnowClaimAction.None;

    public WarmSnowClaimStep Decide(WarmSnowDailyPage frame, long now)
    {
        if (pending != WarmSnowClaimAction.None)
        {
            bool rowConfirmed = frame.Panel == WarmSnowPanel.DailyTasks &&
                (pending == WarmSnowClaimAction.ClaimRelics ? frame.RelicsClaimed : frame.MonstersClaimed);
            if (rowConfirmed)
                Reset();
            else
            {
                if (now > waitUntil)
                {
                    if (frame.Panel == WarmSnowPanel.DailyTasks) Reset();
                    return default;
                }
                return !receiptDismissed && frame.Panel == WarmSnowPanel.Reward && frame.Close is { } confirm
                    ? new(WarmSnowClaimAction.ConfirmReward, confirm) : default;
            }
        }
        if (frame.Panel != WarmSnowPanel.DailyTasks) return default;
        if (frame.ClaimRelics is { } relic && !frame.RelicsClaimed) return new(WarmSnowClaimAction.ClaimRelics, relic);
        if (frame.ClaimMonsters is { } monster && !frame.MonstersClaimed) return new(WarmSnowClaimAction.ClaimMonsters, monster);
        return default;
    }

    public void ConfirmDispatch(WarmSnowClaimAction action, long now)
    {
        if (action == WarmSnowClaimAction.ConfirmReward)
        {
            if (pending != WarmSnowClaimAction.None)
            {
                receiptDismissed = true;
                waitUntil = now + Qpc.Milliseconds(8_000);
            }
        }
        else if (pending == WarmSnowClaimAction.None &&
            action is WarmSnowClaimAction.ClaimRelics or WarmSnowClaimAction.ClaimMonsters)
        {
            pending = action;
            waitUntil = now + Qpc.Milliseconds(8_000);
        }
    }

    public void Reset()
    {
        pending = WarmSnowClaimAction.None;
        waitUntil = 0;
        receiptDismissed = false;
    }
}
