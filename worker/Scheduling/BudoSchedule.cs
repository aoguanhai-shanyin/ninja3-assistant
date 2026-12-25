namespace Ninja3Worker;

// The 27th tournament uses UTC+8. Only the points day can initiate a match.
internal sealed record BudoWindow(string Group, string[] Characters, DateTimeOffset Start, bool Points)
{
    public DateTimeOffset End => Start.AddMinutes(Points ? 90 : 140);
    public bool Open(DateTimeOffset now) => Start <= now && now < End;
    public string Phase => Points ? "积分赛" : "淘汰赛";
    public bool Allows(string name) => Characters.Contains(name.Split('·')[^1], StringComparer.Ordinal);
}

internal static class BudoSchedule
{
    private static readonly BudoWindow[] Windows =
    [
        .. Group(2026, 12, 28, "天枢", ["小黑", "小椒", "卫鲤", "荧"]),
        .. Group(2026, 12, 30, "天璇", ["阿力", "伊鹤", "紫原", "小夜"]),
        .. Group(2027, 1, 4, "天玑", ["琳", "洛青", "兮兰", "戌时", "血影"]),
        .. Group(2027, 1, 6, "天权", ["苍牙", "银枭", "老板娘", "隼白"])
    ];

    private static BudoWindow[] Group(int year, int month, int day, string group, string[] characters)
    {
        var start = new DateTimeOffset(year, month, day, 20, 0, 0, TimeSpan.FromHours(8));
        return [new(group, characters, start, true), new(group, characters, start.AddDays(1), false)];
    }

    public static BudoWindow? ActiveOrNext(DateTimeOffset now) => Windows.FirstOrDefault(window => now < window.End);
    public static BudoWindow? Current(DateTimeOffset now) => ActiveOrNext(now) is { } window && window.Open(now) ? window : null;
}

// Kept by the scheduler across retries and activity reloads for this instance and window.
internal sealed class BudoProgress(BudoWindow window)
{
    public BudoWindow Window { get; } = window;
    private readonly Dictionary<string, int> started = new(StringComparer.Ordinal);

    public bool CanStart(string counter, int value) =>
        !started.TryGetValue(counter, out int previous) || value > previous;

    public void Started(string counter, int value) => started[counter] = value;
}
