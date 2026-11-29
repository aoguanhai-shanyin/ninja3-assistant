namespace Ninja3Worker;

internal sealed record FamilyAbyssOptions(int Squad, int FirstRelay, int SecondRelay, int CardFloor,
    string PercentMode, int PercentValue)
{
    public DateOnly? PaidRelayDay { get; init; }
    public bool AllowPaidRelay => PaidRelayDay == DailyProgress.GameDay(DateTimeOffset.UtcNow) &&
        FamilyAbyssSchedule.BattleOpen(DateTimeOffset.UtcNow);

    public bool UsePercentCard(int? floor, int completed, int? remaining) => PercentMode switch
    {
        "floor" => floor == PercentValue,
        "completed" => completed >= PercentValue,
        "remaining" => remaining < PercentValue,
        _ => false
    };

    public static FamilyAbyssOptions Parse(Func<string, string?> option)
    {
        int Read(string name, int fallback, int min, int max)
        {
            var raw = option(name);
            if (raw is null) return fallback;
            if (int.TryParse(raw, out var value) && value >= min && value <= max) return value;
            throw new ArgumentException($"{name} 取值须为 {min} 至 {max}。");
        }
        int first = Read("--abyss-first-relay", 0, 0, 3), second = Read("--abyss-second-relay", 0, 0, 3);
        if (first == 0 && second != 0) throw new ArgumentException("请先设置第一个深渊接力。");
        if (first != 0 && first == second) throw new ArgumentException("两次深渊接力不能选择同一位置。");
        string mode = option("--abyss-percent-mode") ?? "remaining";
        if (mode is not ("floor" or "completed" or "remaining")) throw new ArgumentException("未知的百分比卡牌条件。");
        DateOnly? paidDay = null;
        if (option("--abyss-paid-relay-date") is { } raw)
        {
            if (!DateOnly.TryParseExact(raw, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date) || date.DayOfWeek != DayOfWeek.Friday)
                throw new ArgumentException("付费接力授权日期须为周五，格式 yyyy-MM-dd。");
            paidDay = date;
        }
        return new(Read("--abyss-squad", 0, 0, 20), first, second, Read("--abyss-card-floor", 1, 1, int.MaxValue),
            mode, Read("--abyss-percent-value", 2, 1, int.MaxValue)) { PaidRelayDay = paidDay };
    }
}

internal static class FamilyAbyssSchedule
{
    private static readonly TimeSpan China = TimeSpan.FromHours(8);

    public static bool PreparationOpen(DateTimeOffset now)
    {
        var local = now.ToOffset(China);
        return local.DayOfWeek == DayOfWeek.Friday && local.Hour == 19 && local.Minute >= 30;
    }

    public static bool BattleOpen(DateTimeOffset now)
    {
        var local = now.ToOffset(China);
        return local.DayOfWeek == DayOfWeek.Friday && local.Hour == 20;
    }

    public static bool RewardsOpen(DateTimeOffset now)
    {
        var local = now.ToOffset(China);
        return local.DayOfWeek == DayOfWeek.Friday && local.TimeOfDay >= new TimeSpan(21, 5, 0);
    }

    public static DateTimeOffset Opening(DateTimeOffset now, bool rewards)
    {
        var local = now.ToOffset(China);
        int days = ((int)DayOfWeek.Friday - (int)local.DayOfWeek + 7) % 7;
        var start = new DateTimeOffset(local.Date.AddDays(days), China)
            .AddHours(rewards ? 21 : 19).AddMinutes(rewards ? 5 : 30);
        return !rewards && now >= start.AddMinutes(90) ? start.AddDays(7) : start;
    }
}
