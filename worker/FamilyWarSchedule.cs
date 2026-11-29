using System.Globalization;
using System.Text.RegularExpressions;

namespace Ninja3Worker;

internal static partial class FamilyWarSchedule
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

    public static DateTimeOffset ActiveOrNextStart(DateTimeOffset now)
    {
        var local = now.ToOffset(Beijing);
        return IsWeekend(local.DayOfWeek) && local.Hour >= 20
            ? new DateTimeOffset(local.Date.AddHours(20), Beijing)
            : NextStart(now);
    }

    public static DateTimeOffset NextStart(DateTimeOffset now)
    {
        var local = now.ToOffset(Beijing);
        var start = new DateTimeOffset(local.Date.AddHours(20), Beijing);
        for (; start <= now || !IsWeekend(start.DayOfWeek); start = start.AddDays(1)) { }
        return start;
    }

    internal static bool CanFill(bool enabled, int? seconds, bool empty, bool alreadyPlaced) =>
        enabled && seconds is > 0 and <= 5 && empty && !alreadyPlaced;

    internal static int? ReadCountdown(string text)
    {
        var match = Countdown().Match(OcrLabels.Compact(text));
        if (!match.Success) return null;
        int seconds = int.Parse(match.Groups["seconds"].Value, CultureInfo.InvariantCulture);
        if (!match.Groups["minutes"].Success) return seconds;
        if (seconds >= 60) return null;
        return int.Parse(match.Groups["minutes"].Value, CultureInfo.InvariantCulture) * 60 + seconds;
    }

    private static bool IsWeekend(DayOfWeek day) => day is DayOfWeek.Saturday or DayOfWeek.Sunday;

    [GeneratedRegex(@"^(?:(?<minutes>[0-9]{1,2})(?:[:：]|分钟?)(?<seconds>[0-9]{1,2})秒?|(?<seconds>[0-9]{1,3})秒)$", RegexOptions.CultureInvariant)]
    private static partial Regex Countdown();
}
