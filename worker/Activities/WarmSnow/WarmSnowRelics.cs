using OpenCvSharp;

namespace Ninja3Worker;

internal enum WarmSnowRelicRank { Unknown = -1, Empty, White, Blue, Purple, Gold }

internal static class WarmSnowRelics
{
    // Prefer the three secondary slots, then fill the core. A core relic can
    // change the full-rage behavior, so avoid it while another slot is empty.
    internal static readonly int[] SlotCenters = [162, 285, 406, 522];
    private static readonly int[] Preference = [3, 2, 1, 0];

    internal static int? Choose(WarmSnowRelicRank incoming, IReadOnlyList<WarmSnowRelicRank> slots)
    {
        if (incoming <= WarmSnowRelicRank.Empty) return null;
        foreach (int index in Preference)
            if (slots[index] == WarmSnowRelicRank.Empty) return index;
        int? best = null;
        foreach (int index in Preference)
            if (slots[index] > WarmSnowRelicRank.Empty && slots[index] < incoming &&
                (best is null || slots[index] < slots[best.Value]))
                best = index;
        return best;
    }

    internal static bool HasGroundGlow(Mat rgba, ScreenPoint point)
    {
        var bounds = new Rect(point.X - 40, point.Y - 34, 80, 57).Intersect(new(0, 0, rgba.Width, rgba.Height));
        return WeekendVision.Share(rgba, bounds, static p =>
            p.Item2 >= 180 && p.Item2 - p.Item0 >= 45 &&
            (p.Item2 - p.Item1 >= 22 || p.Item0 >= 150 && p.Item0 - p.Item1 >= 30), step: 2) >= .085 ||
            WeekendVision.Share(rgba, bounds, static p =>
                p.Item0 >= 190 && p.Item1 >= 102 && p.Item0 - p.Item2 >= 64, step: 2) >= .09;
    }

    internal static WarmSnowRelicRank ReadRank(Mat rgba, Rect bounds)
    {
        Span<int> counts = stackalloc int[5];
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        for (int x = bounds.X; x < bounds.Right; x++)
        {
            var p = rgba.At<Vec4b>(y, x);
            int r = p.Item0, g = p.Item1, b = p.Item2;
            if (r >= 132 && b >= 164 && b - g >= 57 && r - g >= 45)
                counts[(int)WarmSnowRelicRank.Purple]++;
            else if (b >= 169 && g >= 108 && g - r >= 45 && b - r >= 75)
                counts[(int)WarmSnowRelicRank.Blue]++;
            else if (r >= 188 && g >= 95 && r - b >= 94 && g - b >= 36 && r - g >= 18)
                counts[(int)WarmSnowRelicRank.Gold]++;
            else if (Math.Min(r, Math.Min(g, b)) >= 188 && Math.Max(r, Math.Max(g,b)) - Math.Min(r, Math.Min(g,b)) <= 26)
                counts[(int)WarmSnowRelicRank.White]++;
        }
        var best = WarmSnowRelicRank.Unknown;
        int minimum = Math.Max(16, bounds.Width * bounds.Height / 40);
        for (int i = 1; i < counts.Length; i++)
            if (counts[i] >= minimum && (best == WarmSnowRelicRank.Unknown || counts[i] > counts[(int)best]))
                best = (WarmSnowRelicRank)i;
        return best;
    }
}
