namespace Ninja3Worker;

internal static class DailyCountdown
{
    // 23小时00秒 becomes 22小时59分 on the next tick. Only the latter omits seconds.
    internal static int HiddenSeconds(string? text) =>
        text is not null && text.Contains("小时", StringComparison.Ordinal) && text.Contains('分') && !text.Contains('秒')
            ? 59 : 0;
}
