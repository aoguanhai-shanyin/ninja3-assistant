namespace Ninja3Worker;

internal static class WarmSnowReturnFlow
{
    // A work budget stops new combat; it must not discard the last settled room.
    // Drain the verified reward page once before leaving. A scheduler handoff
    // or a closed event takes priority and never opens a new battle.
    internal static ScreenPoint? LandingAction(WarmSnowDailyPage page, bool readTasks, bool leaving,
        bool handoff, bool budgetEnded, bool eventOpen, ScreenPoint? solo) =>
        page.Panel != WarmSnowPanel.Landing ? null :
        leaving || handoff || !eventOpen ? page.Close :
        readTasks ? page.Next : budgetEnded ? page.Close : solo;

    // Returning from a result or saving a run is not proof of a daily kill.
    // The caller must verify the resulting landing/task page on a fresh frame.
    public static ScreenPoint? FindReturn(WarmSnowDailyPage page) => page.Panel switch
    {
        WarmSnowPanel.RunResults => page.Next,
        WarmSnowPanel.Talents => page.Close ?? page.Next,
        WarmSnowPanel.RunExitMenu => page.Close,
        _ => null
    };
}
