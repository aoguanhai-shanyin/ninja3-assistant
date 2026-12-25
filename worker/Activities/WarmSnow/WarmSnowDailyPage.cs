using OpenCvSharp;

namespace Ninja3Worker;

internal enum WarmSnowPanel { Unknown, Home, Hall, Landing, DailyTasks, Reward, RunResults, Talents, RunExitMenu, Maintenance }

internal readonly record struct WarmSnowDailyPage(WarmSnowPanel Panel, ScreenPoint? Next = null, ScreenPoint? Close = null,
    int? Relics = null, int? Monsters = null, ScreenPoint? ClaimRelics = null, ScreenPoint? ClaimMonsters = null,
    bool RelicsClaimed = false, bool MonstersClaimed = false)
{
    public static bool IsOpen(DateTimeOffset now) =>
        now >= new DateTimeOffset(2026, 12, 10, 4, 0, 0, TimeSpan.Zero) &&
        now < new DateTimeOffset(2026, 12, 30, 16, 0, 0, TimeSpan.Zero);

    public static WarmSnowDailyPage Read(GameScreenReader reader, Mat upright)
    {
        if (reader.Match("warm-snow/reward-snowflake") is not null &&
            reader.Match("warm-snow/reward-confirm") is { } confirm)
            return new(WarmSnowPanel.Reward, Close: confirm);
        if (reader.Match("warm-snow/result-title") is not null &&
            reader.Match("warm-snow/result-return") is { } leaveResults)
            return new(WarmSnowPanel.RunResults, Next: leaveResults);
        var talentLife = reader.Match("warm-snow/talent-life");
        var talentWallet = reader.Match("warm-snow/talent-wallet");
        if (talentLife is not null || talentWallet is not null)
        {
            // A node dialog may cover the return button. Treat it as part of
            // the same panel; never expose a covered control as a valid return.
            if (talentLife is not null && talentWallet is not null &&
                reader.Match("warm-snow/talent-upgrade") is { } upgrade &&
                reader.Match("warm-snow/talent-cost-soul",
                    new Rect(upgrade.X - 48, upgrade.Y - 101, 85, 75)) is not null)
                return new(WarmSnowPanel.Talents, Close: WarmSnowTalentFlow.DismissPoint);
            if (reader.Match("warm-snow/talent-return") is { } leaveTalents)
                return new(WarmSnowPanel.Talents, Next: leaveTalents);
        }
        if (reader.Match("warm-snow/exit-title") is not null &&
            reader.Match("warm-snow/exit-temporary") is { } suspend)
            return new(WarmSnowPanel.RunExitMenu, Close: suspend);
        if (reader.Match("warm-snow/tasks-title") is not null)
        {
            // Only inspect rows in the daily section above the separately headed achievements.
            // A misplaced, partially loaded, or scrolled panel cannot produce a claim.
            if (reader.Match("warm-snow/tasks-achievements") is null ||
                reader.Match("warm-snow/daily-relic-row") is not { } relic ||
                reader.Match("warm-snow/daily-monster-row") is not { } monster)
                return default;
            int? relicSlot = Row(relic), monsterSlot = Row(monster);
            if (relicSlot is null || monsterSlot is null || relicSlot == monsterSlot) return default;
            var relicState = ReadRow(reader, upright, relicSlot.Value);
            var monsterState = ReadRow(reader, upright, monsterSlot.Value);
            return new(WarmSnowPanel.DailyTasks, Close: reader.Match("warm-snow/tasks-close"),
                Relics: relicState.Progress, Monsters: monsterState.Progress,
                ClaimRelics: relicState.Claim, ClaimMonsters: monsterState.Claim,
                RelicsClaimed: relicState.Claimed, MonstersClaimed: monsterState.Claimed);
        }
        if (reader.Match("warm-snow/landing-title") is not null &&
            reader.Match("warm-snow/tasks-icon") is { } tasks)
            return new(WarmSnowPanel.Landing, tasks, new(78, 63));
        if (reader.Match("warm-snow/hall-title") is not null)
        {
            if (ClosedCard(upright)) return new(WarmSnowPanel.Maintenance);
            if (reader.Match("warm-snow/hall-card") is { } card)
                return new(WarmSnowPanel.Hall, card, new(78, 54));
        }
        if (reader.IsLoginHome(allowDailyVariant: true) &&
            reader.Match("warm-snow/home-entry") is { } entry)
            return new(WarmSnowPanel.Home, entry);
        return default;
    }

    // During maintenance the left card itself is dimmed. The separate transient
    // maintenance banner never appears, and the normal entrance is not actionable.
    private static bool ClosedCard(Mat rgba)
    {
        bool NoticeLine(int y)
        {
            Rect line = new(243, y, 257, 45);
            return WeekendVision.Share(rgba, line, static p => WeekendVision.Minimum(p) > 200, step: 2) is > .23 and < .4 &&
                WeekendVision.Share(rgba, line, static p => p.Item2 > 150 && p.Item2 - p.Item0 > 84 &&
                    p.Item2 - p.Item1 > 110, step: 2) is > .10 and < .23;
        }
        return NoticeLine(357) && NoticeLine(407) &&
            WeekendVision.Share(rgba, new(295, 217, 208, 114), static p => WeekendVision.Maximum(p) < 85, step: 4) > .92 &&
            WeekendVision.Share(rgba, new(320, 510, 178, 100), static p => WeekendVision.Maximum(p) < 85, step: 4) > .92;
    }

    private static int? Row(ScreenPoint title) => title.Y switch
    {
        >= 194 and <= 223 => 0,
        >= 294 and <= 326 => 1,
        _ => null
    };

    private static (int? Progress, ScreenPoint? Claim, bool Claimed) ReadRow(
        GameScreenReader reader, Mat upright, int row)
    {
        int offset = row * 104;
        if (reader.Match("warm-snow/daily-claimed", new Rect(894, 188 + offset, 107, 36)) is not null)
            return (3, null, true);
        if (reader.Match("warm-snow/daily-claim", new Rect(912, 177 + offset, 154, 53)) is { } claim)
            return (3, claim, false);
        // Three filled cells alone never authorize a claim.
        return (ReadProgress(upright, 214 + offset), null, false);
    }

    // The live 173-pixel track fills in thirds. The center of every third must
    // be a known color; a button, overlay or unknown skin is not a completion.
    internal static int? ReadProgress(Mat upright, int y)
    {
        int count = 0;
        bool gap = false;
        foreach (int x in new[] { 927, 985, 1042 })
        {
            var p = upright.At<Vec4b>(y, x);
            bool gold = p.Item0 >= 224 && p.Item1 is >= 151 and <= 222 && p.Item2 <= 124;
            bool empty = p.Item0 is >= 67 and <= 117 && p.Item1 is >= 55 and <= 105 &&
                p.Item2 is >= 39 and <= 90 && p.Item0 >= p.Item2 + 12;
            if (empty) gap = true;
            else if (gold && !gap) count++;
            else return null;
        }
        return count;
    }
}
