using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceBambooDeck
{
    internal static bool HasUpperDeck(Mat rgba, int progress)
    {
        // The earlier bamboo fork has the opposite safe route. A missing
        // pointer or a platform seen without its lower rope cannot enter here.
        if (progress is < 571 or > 600 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4 ||
            RaceSprings.BambooShare(rgba) < .65) return false;

        // On the lower route the rope sits at y516. Smoke and inverted spikes
        // can cover one half, but a narrow exposed run must still be visible.
        // Landing on the upper route shifts the rope out of this band.
        var rows = rgba.AsRows<Vec4b>();
        var rope = rows[516];
        var above = rows[490];
        var below = rows[540];
        int dark = 0, thin = 0;
        for (int x = 280; x <= 1080; x += 8)
        {
            if (Maximum(rope[x]) > 35) continue;
            dark++;
            if (above[x].Item1 > 72 && below[x].Item1 > 72) thin++;
        }
        if (dark < 45 || thin < 22) return false;

        // A green lip over a dark wooden beam enters from the right. Require
        // at least 144 px ahead of the runner, allowing two missing samples.
        var lip = rows[192];
        var beam = rows[206];
        int width = 0, misses = 0;
        for (int x = 360; x <= 1080; x += 8)
        {
            var top = lip[x];
            var bottom = beam[x];
            if (top.Item1 > 76 && top.Item1 - top.Item0 >= 20 && top.Item1 - top.Item2 >= 18 &&
                Maximum(bottom) <= 72 && bottom.Item1 > 16 && top.Item1 - bottom.Item1 >= 42)
            {
                misses = 0;
                if (++width >= 18) return true;
            }
            else if (++misses >= 3) width = 0;
        }
        return false;
    }
}
