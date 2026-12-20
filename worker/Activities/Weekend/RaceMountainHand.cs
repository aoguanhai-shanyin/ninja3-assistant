using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceMountainHand
{
    internal static bool HasGroundHand(Mat rgba, int progress)
    {
        if (progress is < 400 or > 417 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4) return false;

        // A white runner above the sea can resemble the upright bones.
        // Require the dark mountain backdrop before examining the ground.
        if (Share(rgba, new Rect(135, 124, 955, 205), static p =>
            p.Item0 < 44 && p.Item1 < 115 && p.Item2 >= 68 && p.Item2 > p.Item1 + 19 &&
            p.Item1 > p.Item0 + 20, 12) < .18) return false;

        var rows = rgba.AsRows<Vec4b>();
        for (int y = 388; y <= 520; y += 4)
        {
            var palm = rows[y - 20];
            var foot = rows[y + 80];
            var floor = rows[y + 84];
            for (int x = 452; x <= 1192; x += 4)
            {
                // A narrow hand above a jointed shaft, a black base and a
                // broad blue platform. Floating rings alone never qualify.
                if (!White(palm[x]) || !White(rows[y - 16][x]) || White(palm[x - 20]) ||
                    White(palm[x + 20]) || Maximum(foot[x + 12]) > 48 || Maximum(foot[x + 16]) > 48)
                    continue;
                if (Bone(rows[y + 12], x) && Bone(rows[y + 32], x) && Bone(rows[y + 56], x) &&
                    Ground(floor[x - 72]) && Ground(floor[x - 40]) && Ground(floor[x + 56])) return true;
            }
        }
        return false;

        static bool White(Vec4b p) => Minimum(p) >= 145 && Maximum(p) - Minimum(p) <= 66;
        static bool Bone(ReadOnlySpan<Vec4b> row, int x) => White(row[x - 4]) || White(row[x]) || White(row[x + 4]);
        static bool Ground(Vec4b p) => p.Item0 <= 70 && p.Item1 >= 100 && p.Item2 >= 132 &&
            p.Item2 - p.Item1 >= 18 && p.Item1 - p.Item0 >= 62;
    }
}
