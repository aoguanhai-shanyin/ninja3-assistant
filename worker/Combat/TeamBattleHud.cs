using OpenCvSharp;

namespace Ninja3Worker;

internal static class TeamBattleHud
{
    public const int Slots = 8;
    private static readonly int[] ActionColumns = [522, 634, 748];
    private static readonly Point[][] CardRim = Enumerable.Range(0, 48)
        .Select(ray => Enumerable.Range(34, 8).Select(radius =>
            new Point((int)Math.Round(radius * Math.Cos(ray * Math.Tau / 48)),
                (int)Math.Round(radius * Math.Sin(ray * Math.Tau / 48)))).ToArray()).ToArray();

    public static ScreenPoint? Ready(Mat rgba, bool oni, int slot)
    {
        if (slot < ActionColumns.Length)
        {
            var center = new ScreenPoint(ActionColumns[slot], oni ? 669 : 618);
            return HayabusaWeapons.HasReadySmallSlot(rgba, center) ? center : null;
        }
        if (slot < 6) return PickedCard(rgba, new(ActionColumns[slot - 3], 568));
        var weapon = new ScreenPoint(slot == 6 ? 380 : 900, 628);
        return HayabusaWeapons.HasReadyLargeSlot(rgba, weapon) && !DisabledWeapon(rgba, weapon) ? weapon : null;
    }

    internal static bool DisabledWeapon(Mat rgba, ScreenPoint point)
    {
        // The disabled icon can have a bright outer ring too. Its white slash crosses the whole icon.
        int lit = 0;
        for (int offset = -27; offset <= 27; offset += 9)
            if (WeekendVision.Minimum(rgba.At<Vec4b>(point.Y - offset, point.X + offset)) >= 175)
                lit++;
        return lit >= 6;
    }

    private static unsafe ScreenPoint? PickedCard(Mat rgba, ScreenPoint center)
    {
        // A picked-up card has both a dark ring and bright artwork. Dark scenery alone is not enough.
        int stride = checked((int)rgba.Step());
        byte* origin = (byte*)rgba.Ptr(center.Y) + center.X * 4;
        int rim = 0;
        foreach (var ray in CardRim)
        {
            int dark = 0;
            foreach (var offset in ray)
                if (Maximum(origin + offset.Y * stride + offset.X * 4) < 43) dark++;
            if (dark >= 3) rim++;
        }
        if (rim < 40) return null;

        int lit = 0;
        for (int dy = -24; dy <= 24; dy += 3)
            for (int dx = -24; dx <= 24; dx += 3)
                if (Maximum(origin + dy * stride + dx * 4) >= 138) lit++;
        return lit >= 65 ? center : null;

        static int Maximum(byte* p) => Math.Max(p[0], Math.Max(p[1], p[2]));
    }
}
