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
        int missing = 0;
        for (int offset = -27; offset <= 27; offset += 9)
            if (WeekendVision.Minimum(rgba.At<Vec4b>(point.Y - offset, point.X + offset)) < 175 &&
                ++missing == 2) return false;
        return true;
    }

    private static unsafe ScreenPoint? PickedCard(Mat rgba, ScreenPoint center)
    {
        // A picked-up card has both a dark ring and bright artwork. Dark scenery alone is not enough.
        int stride = checked((int)rgba.Step());
        byte* origin = (byte*)rgba.Ptr(center.Y) + center.X * 4;
        int rim = 0, misses = 0;
        foreach (var ray in CardRim)
        {
            int dark = 0;
            foreach (var offset in ray)
            {
                var p = origin + offset.Y * stride + offset.X * 4;
                if (p[0] < 43 && p[1] < 43 && p[2] < 43 && ++dark == 3) break;
            }
            if (dark >= 3)
            {
                if (++rim == 40) break;
            }
            else if (++misses > CardRim.Length - 40) return null;
        }

        int lit = 0;
        for (int dy = -24; dy <= 24; dy += 3)
            for (int dx = -24; dx <= 24; dx += 3)
            {
                var p = origin + dy * stride + dx * 4;
                if ((p[0] >= 138 || p[1] >= 138 || p[2] >= 138) && ++lit == 65) return center;
            }
        return null;
    }
}
