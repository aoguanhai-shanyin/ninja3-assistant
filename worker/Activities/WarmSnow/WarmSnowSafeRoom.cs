using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class WarmSnowSafeRoom
{
    private enum Recovery { None, Rechecking, Resuming, Confirmed }
    private Recovery recovery;

    // A saved run may resume between chapters after the daily reset. Travel is
    // allowed only when both rows are known and there is still progress to earn.
    internal static bool HasPendingDaily(int? relics, int? kills) =>
        relics is >= 0 and <= 3 && kills is >= 0 and <= 3 && (relics < 3 || kills < 3);

    internal static WarmSnowRunPage ChapterConfirmation(GameScreenReader reader) =>
        reader.Match("warm-snow/chapter-title") is not null && reader.Match("warm-snow/chapter-enter") is { } enter
            ? new(WarmSnowRunStage.ChapterConfirm, enter, Exit: new(889, 226)) : default;

    internal bool CanUseDailyPortal(int? relics, int? kills, bool relicClaimed, bool killClaimed)
    {
        if (relicClaimed) return !killClaimed && kills is >= 0 and < 3;
        // A run carried across reset can have an open exit but no remaining
        // pickups. Require a fresh daily readback after the stalled-room check.
        return recovery is Recovery.Resuming or Recovery.Confirmed && relics is >= 0 and < 3 &&
            (killClaimed || kills is >= 0 and < 3);
    }

    internal bool TryRecheck(WarmSnowRunPage room, long stalled, Mat? dailyRoom = null)
    {
        if (recovery != Recovery.None || room.Stage is not (WarmSnowRunStage.SafeRoom or WarmSnowRunStage.RestStatueApproach) || room.Exit is null ||
            stalled < Qpc.Milliseconds(12_000)) return false;
        // Daily mode needs an open unlabelled portal in this verified room.
        // An ordinary empty room or a fading door cannot trigger a temporary exit.
        if (dailyRoom is not null && (room.Stage != WarmSnowRunStage.SafeRoom ||
            WarmSnowUnlabelledPortal.Read(dailyRoom) is null)) return false;
        recovery = Recovery.Rechecking;
        return true;
    }

    // The temporary exit and the daily panel do not prove the room was cleared.
    internal bool ConfirmProgress(WarmSnowDailyPage page, WarmSnowRunPage room, bool battle)
    {
        if (recovery == Recovery.Rechecking && page.Panel == WarmSnowPanel.DailyTasks)
            recovery = Recovery.Resuming;
        if (recovery != Recovery.Resuming) return false;
        if (!battle && page.Panel != WarmSnowPanel.RunResults &&
            !(page.Panel == WarmSnowPanel.Unknown && room.Point is not null &&
                room.Stage is WarmSnowRunStage.Portal or WarmSnowRunStage.BossConfirm or WarmSnowRunStage.BookSelect
                    or WarmSnowRunStage.ChapterConfirm or WarmSnowRunStage.ClearConfirm)) return false;
        recovery = Recovery.Confirmed;
        return true;
    }

    // The regular reader already verified the room timer and menu and found
    // no actionable control. Never replace a known door, reward or dialogue.
    internal static WarmSnowRunPage Resolve(GameScreenReader reader, Mat rgba, WarmSnowRunPage room, bool explore,
        bool pendingDaily = false)
    {
        if (room.Stage != WarmSnowRunStage.SafeRoom || room.Exit is null) return room;
        bool mayAdvance = explore || pendingDaily;

        // The guide's hair and cape animate separately. The two speeches have
        // different anchors, but the pin, ribbon and robe must all be present.
        if (reader.Match("warm-snow/clear-guide-dialog") is { } ending &&
            HasGuide(rgba, ending.X - 99, ending.Y + 140))
            return new(WarmSnowRunStage.ClearGuide, new(ending.X - 99, ending.Y + 175), room.Exit);
        if (mayAdvance && reader.Match("warm-snow/chapter-guide-dialog") is { } warning &&
            HasGuide(rgba, warning.X - 65, warning.Y + 144))
            return new(WarmSnowRunStage.ChapterGuide, new(warning.X - 65, warning.Y + 144), room.Exit);

        // Named bosses replace the usual "首领" label and fill the dark portal.
        if (mayAdvance && FindBossPortal(rgba) is { } boss)
            return new(WarmSnowRunStage.Portal, boss, room.Exit);

        // The steps behind the head change the background of the usual .92
        // template. Require both flames and the stone plinth on this variant.
        if (mayAdvance && reader.Match("warm-snow/rest-statue", threshold: .82) is { } statue &&
            HasRestStatue(rgba, statue))
            return new(WarmSnowRunStage.RestStatueApproach, new(statue.X, statue.Y + 110), room.Exit);

        // Bright moving wisps can cover the engraving. A weaker body match
        // alone cannot authorize a tap: require the two body colors and lotus.
        if (reader.Match("warm-snow/room-soul-vessel", threshold: .73) is { } vessel &&
            WarmSnowRunPage.ConfirmLitVessel(rgba, vessel) && vessel.Y >= 128 &&
            WeekendVision.Share(rgba, new(vessel.X - 29, vessel.Y - 128, 58, 34), Gold, step: 2) >= .40)
            return new(WarmSnowRunStage.Chest, vessel, room.Exit);
        if (pendingDaily && reader.Match("warm-snow/portal-healing") is { } healing)
            return new(WarmSnowRunStage.Portal, healing, room.Exit);
        return room;
    }

    private static bool HasRestStatue(Mat rgba, ScreenPoint head)
    {
        int x = head.X, y = head.Y;
        if (x < 108 || x + 110 > rgba.Width || y < 42 || y + 212 > rgba.Height) return false;
        return WeekendVision.Share(rgba, new(x - 108, y - 42, 34, 88), Flame, step: 2) >= .28 &&
            WeekendVision.Share(rgba, new(x + 76, y - 42, 34, 88), Flame, step: 2) >= .28 &&
            WeekendVision.Share(rgba, new(x - 67, y + 188, 134, 24), static p =>
                p.Item0 < 75 && p.Item1 is >= 65 and < 155 && p.Item2 > 75 && p.Item2 - p.Item0 >= 38, step: 2) >= .55;

        static bool Flame(Vec4b p) => p.Item0 <= 145 && p.Item1 >= 210 && p.Item2 >= 202 && p.Item1 - p.Item0 >= 80;
    }

    private static ScreenPoint? FindBossPortal(Mat rgba)
    {
        // The red mask and white-haired boss share a dark circular portrait rim.
        // Keep the threshold below the portal's gray interior so it stays separate.
        using var band = new Mat(rgba, new Rect(0, 300, rgba.Width, 130));
        using var rim = new Mat();
        Cv2.InRange(band, Scalar.All(0), new Scalar(34, 34, 34, 255), rim);
        Cv2.FindContours(rim, out Point[][] faces, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var face in faces)
        {
            var bounds = Cv2.BoundingRect(face);
            if (bounds.Width is < 108 or > 116 || bounds.Height is < 108 or > 116 ||
                Cv2.ContourArea(face) is < 9000 or > 10500) continue;
            int x = bounds.X + bounds.Width / 2;
            int y = 300 + bounds.Y + bounds.Height / 2;
            if (x < 124 || x + 124 > rgba.Width ||
                WeekendVision.Share(rgba, new(x - 35, y - 35, 70, 70), static p =>
                    WeekendVision.Maximum(p) >= 135, step: 2) < .40) continue;
            // Require both luminous edges, the gold name and the gray approach prompt.
            if (WeekendVision.Share(rgba, new(x - 123, y - 22, 25, 59), Glow, step: 2) >= .38 &&
                WeekendVision.Share(rgba, new(x + 98, y - 22, 25, 59), Glow, step: 2) >= .38 &&
                WeekendVision.Share(rgba, new(x - 59, y + 65, 118, 30), Gold, step: 2) >= .16 &&
                WeekendVision.Share(rgba, new(x - 61, y + 170, 122, 21), static p =>
                    p.Item0 is >= 149 and <= 175 && p.Item1 is >= 171 and <= 192 &&
                    p.Item1 - p.Item0 >= 12 && Math.Abs(p.Item1 - p.Item2) <= 10, step: 2) >= .15)
                return new(x, y);
        }
        return null;

        static bool Glow(Vec4b p) => p.Item0 >= 157 && p.Item1 >= 216 && p.Item2 >= 240;
    }

    private static bool HasGuide(Mat rgba, int x, int y) =>
        x >= 29 && x + 26 <= rgba.Width && y >= 31 && y + 82 <= rgba.Height &&
        WeekendVision.Share(rgba, new(x - 9, y - 31, 21, 19), Gold, step: 2) >= .13 &&
        WeekendVision.Share(rgba, new(x - 29, y - 12, 27, 22), static p =>
            p.Item0 >= 175 && p.Item0 > p.Item1 + 25 && p.Item0 > p.Item2 + 19 &&
            p.Item1 > 95 && p.Item2 > 95, step: 2) >= .20 &&
        WeekendVision.Share(rgba, new(x - 13, y + 38, 39, 44), static p =>
            p.Item0 > 60 && p.Item0 > p.Item1 + 32 && p.Item0 > p.Item2 + 20 && p.Item1 < 110, step: 2) >= .18;

    private static bool Gold(Vec4b p) =>
        p.Item0 >= 150 && p.Item1 > 115 && p.Item0 >= p.Item1 &&
        p.Item0 - p.Item2 >= 35 && p.Item1 - p.Item2 >= 22;
}
