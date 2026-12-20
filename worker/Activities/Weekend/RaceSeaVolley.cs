using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceSeaVolley
{
    internal static bool HasVolley(Mat rgba, int progress)
    {
        if (progress is < 520 or > 546 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return false;

        var rows = rgba.AsRows<Vec4b>();
        int water = 0;
        for (int y = 390; y <= 516; y += 18)
        for (int x = 594; x <= 954; x += 18)
        {
            var p = rows[y][x];
            if (p.Item0 < 65 && p.Item1 > 120 && p.Item2 > 164 && p.Item2 >= p.Item1 + 14)
                water++;
        }
        if (water < 125) return false;

        // Early sights still track the runner. Wait for the five reticles to
        // line up over the flat sea, before the first arrow enters the lane.
        for (int x = 444; x <= 550; x++)
        {
            bool red = Ink(rows[362][x], true);
            int rings = 0;
            if (Cross(rows, x, 362, red, ref rings) && Cross(rows, x, 418, red, ref rings) &&
                Cross(rows, x, 466, red, ref rings) && Cross(rows, x, 303, red, ref rings) &&
                Cross(rows, x, 245, red, ref rings) && rings >= 4)
                return true;
        }
        return false;
    }

    // The centres flash red and white together. Their hollow corners separate
    // them from explosions. Rotating gaps can hide one pair of rim samples.
    private static bool Cross(MatRowAccessor<Vec4b> rows, int x, int y, bool red, ref int rings)
    {
        var middle = rows[y];
        if (!Ink(middle[x], red)) return false;
        var below = rows[y + 3];
        int arms = 0;
        if (Ink(middle[x - 3], red)) arms++;
        if (Ink(middle[x + 3], red)) arms++;
        if (Ink(rows[y - 3][x], red)) arms++;
        if (Ink(below[x], red)) arms++;
        if (arms < 3) return false;

        int corners = 0;
        if (Ink(rows[y - 8][x - 8], red)) corners++;
        if (Ink(rows[y - 8][x + 8], red)) corners++;
        if (Ink(rows[y + 8][x - 8], red)) corners++;
        if (Ink(rows[y + 8][x + 8], red)) corners++;
        if (corners > 1) return false;
        bool left = false, right = false;
        for (int d = 13; d <= 25; d++)
        {
            left |= Ink(below[x - d], red);
            right |= Ink(below[x + d], red);
            if (!left || !right) continue;
            rings++;
            break;
        }
        return true;
    }

    private static bool Ink(Vec4b p, bool red) => red
        ? p.Item0 >= 168 && p.Item1 <= 105 && p.Item2 <= 110 && p.Item0 - p.Item1 >= 90
        : Minimum(p) >= 190 && Maximum(p) - Minimum(p) <= 40;
}
