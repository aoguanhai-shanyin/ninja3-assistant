using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceMountainRope
{
    internal static bool HasLowerLane(Mat rgba, int progress)
    {
        // Flying birds cross above the long mountain rope. At x565 the board
        // can already appear, even if the end of the rope is still in view.
        if (progress is < 539 or >= 565 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4) return false;

        if (Share(rgba, new Rect(135, 124, 955, 301), static p =>
            p.Item2 > 108 && p.Item2 > p.Item1 + 19 && p.Item1 > p.Item0 + 24, 12) < .65) return false;

        // Camera height follows the runner. A short floating ledge, a thick
        // platform and a gap must all leave crossing decisions to the normal path.
        var rows = rgba.AsRows<Vec4b>();
        for (int y = 412; y <= 568; y += 4)
        {
            var rope = rows[y];
            var above = rows[y - 24];
            var below = rows[y + 24];
            int dark = 0, clear = 0, missing = 0;
            for (int x = 312; x <= 1096; x += 8)
            {
                if (Maximum(rope[x]) <= 32)
                {
                    missing = 0;
                    dark++;
                    if (Sky(above[x]) && Sky(below[x])) clear++;
                }
                else if (++missing >= 4) break;
                if (x == 1096 && dark >= 88 && clear >= 76) return true;
            }
        }
        return false;

        static bool Sky(Vec4b p) => p.Item2 > 80 && p.Item2 > p.Item0 + 24;
    }
}
